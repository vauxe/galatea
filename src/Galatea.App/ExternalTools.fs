namespace Galatea.App

open System
open System.IO
open System.Text
open System.Text.Json
open System.Threading.Tasks
open Galatea.Core

// The runtime's provisionable external tools: a minimal set of external primitives — fs (structured / multimodal file
// I/O over an allowed workspace) and run (a shell, the universal local actuator) — each a Tool registered as data
// behind the one CallTool verb, bounded by ToolAccess (ToolAccess.fs). Owner-provisioned; default none, so the
// runtime instance reaches no external system until configured. Honest at the tool outcome boundary: outside ToolAccess it refuses; no answer at all
// (timeout / unreachable) raises → the shell folds it to an attributed ToolResolved Refused (a tool gave no answer; ModelError
// is reserved for model-call failures), never a fabricated success. A multimodal result
// (an image file) comes back as an Image part through the BlobStore port — the reason ToolOutcome carries Part list.
// (Search / network / sequencing are `run` — `a && b | c` via the resolved shell; an external service is `mcp`.)
module ExternalTools =

    let validForStore (storeDir: string) (g: ToolAccessConfig) : bool =
        let access: ToolAccess =
            { reads = g.reads
              writes = g.writes
              timeout = TimeSpan.FromSeconds g.timeoutSec }

        match ToolAccess.validate storeDir access with
        | Ok _ -> true
        | Error _ -> false

    // ---- arg parsing: a tool's opaque Args string is a JSON object OR a bare single value ----

    // The value of `name` from a JSON-object args string. `bareOk`: when the args aren't a JSON object, take the
    // bare string AS the value (for a single-field tool — fetch a URL, read a path); a multi-field tool sets it
    // false so a bare string can't alias every field to the same value. A bare value must not start with '{'.
    let private field (bareOk: bool) (name: string) (Args a) : string =
        let a = if isNull a then "" else a.Trim()

        if a.StartsWith("{", StringComparison.Ordinal) then
            try
                use doc = JsonDocument.Parse a

                match doc.RootElement.TryGetProperty name with
                | true, v when v.ValueKind = JsonValueKind.String -> v.GetString()
                | true, v -> v.GetRawText()
                | _ -> ""
            with _ ->
                ""
        elif bareOk then
            a
        else
            ""

    let private arg name args = field true name args // single-value tool: a bare string is the value
    let private argStrict name args = field false name args // multi-field tool: object only

    // A boolean field (for run's interactive / close). Only an explicit JSON `true` counts.
    let private argBool (name: string) (Args a) : bool =
        let a = if isNull a then "" else a.Trim()

        if a.StartsWith("{", StringComparison.Ordinal) then
            try
                use doc = JsonDocument.Parse a

                match doc.RootElement.TryGetProperty name with
                | true, v -> v.ValueKind = JsonValueKind.True
                | _ -> false
            with _ ->
                false
        else
            false

    // An optional integer field (for fs_read's offset / limit). None if absent/malformed/non-object.
    let private argInt (name: string) (Args a) : int option =
        let a = if isNull a then "" else a.Trim()

        if a.StartsWith("{", StringComparison.Ordinal) then
            try
                use doc = JsonDocument.Parse a

                match doc.RootElement.TryGetProperty name with
                | true, v when v.ValueKind = JsonValueKind.Number ->
                    match v.TryGetInt32() with
                    | true, n -> Some n
                    | _ -> None
                | _ -> None
            with _ ->
                None
        else
            None

    // ---- fs: an allowed workspace (NOT the store — ToolAccess.validate excludes it) ----

    [<Literal>]
    let private maxRead = 262144 // 256 KiB — bound one file read into one attention window

    let fsRead (blobs: BlobStore) (access: ToolAccess) : ToolRegistry.Handler =
        fun args ->
            task {
                let path = arg "path" args
                let offset = argInt "offset" args // 1-based first line (default 1)
                let limit = argInt "limit" args // max lines (default: to the byte limit)

                if path = "" then
                    return Refused "bad args: expected a path"
                else
                    // operate on the resolved real path (the one `within` validates), not the raw arg — see ToolAccess.canonical
                    let real = ToolAccess.canonical path

                    if not (ToolAccess.within access.reads real) then
                        return Refused "not permitted: path is outside the allowed reads"
                    elif not (File.Exists real) then
                        return Returned [ Text "(no such file)" ] // the boundary allowed it; the file simply isn't there
                    else
                        try
                            match Format.imageMediaTypeOf real with
                            | Some mt ->
                                let! ref = blobs.put mt (File.ReadAllBytes real)
                                return Returned [ Image ref ] // a slice of an image is meaningless — offset/limit ignored
                            | None ->
                                let bytes = File.ReadAllBytes real
                                let headLen = min bytes.Length 8192
                                // a NUL in the preview ⇒ binary (a PDF / archive / executable): say so honestly rather than
                                // decode it to mojibake. (A native non-image document part awaits a core Part case.)
                                if bytes.Length > 0 && Array.exists ((=) 0uy) bytes.[0 .. headLen - 1] then
                                    return
                                        Returned
                                            [ Text(sprintf "(binary file — %d bytes; not shown as text)" bytes.Length) ]
                                else
                                    let text = Encoding.UTF8.GetString bytes
                                    // an optional line slice: offset is 1-based, limit caps the count; absent = the whole file.
                                    // Split on '\n' only (never normalize CRLF) so a slice stays byte-faithful to the file —
                                    // a multi-line snippet read then handed to fs_edit must still match on disk.
                                    let sliced =
                                        match offset, limit with
                                        | None, None -> text
                                        | _ ->
                                            let lines = text.Split('\n')
                                            let start = min (max 0 ((defaultArg offset 1) - 1)) lines.Length
                                            let kept = lines |> Array.skip start

                                            let kept =
                                                match limit with
                                                | Some n -> Array.truncate (max 0 n) kept
                                                | None -> kept

                                            String.concat "\n" kept

                                    let body =
                                        if sliced.Length <= maxRead then
                                            sliced
                                        else
                                            // back off a split surrogate pair so the cut never emits a lone U+FFFD
                                            let cut =
                                                if maxRead > 0 && Char.IsHighSurrogate sliced.[maxRead - 1] then
                                                    maxRead - 1
                                                else
                                                    maxRead

                                            sliced.Substring(0, cut)
                                            + sprintf "\n(truncated; %d chars total)" sliced.Length

                                    return Returned [ Text body ]
                        with ex ->
                            return Returned [ Text("(read failed: " + ex.Message + ")") ] // the tool's own failure, opaque
            }

    let fsWrite (access: ToolAccess) : ToolRegistry.Handler =
        fun args ->
            task {
                let path = argStrict "path" args // object-only: a bare string must not alias path = content
                let content = argStrict "content" args

                if path = "" then
                    return Refused "bad args: expected {path, content}"
                else
                    let real = ToolAccess.canonical path // write to the resolved path `within` validated (see ToolAccess.canonical)

                    if not (ToolAccess.within access.writes real) then
                        return Refused "not permitted: path is outside the allowed writes"
                    else
                        try
                            let parent = Path.GetDirectoryName real

                            if not (String.IsNullOrEmpty parent) then
                                Directory.CreateDirectory parent |> ignore

                            File.WriteAllText(real, content)

                            return
                                Returned
                                    [ Text(sprintf "wrote %d bytes to %s" (Encoding.UTF8.GetByteCount content) path) ]
                        with ex ->
                            return Returned [ Text("(write failed: " + ex.Message + ")") ]
            }

    let fsEdit (access: ToolAccess) : ToolRegistry.Handler =
        fun args ->
            task {
                let path = argStrict "path" args // object-only: a bare string must not alias the three fields
                let oldS = argStrict "old" args
                let newS = argStrict "new" args

                if path = "" || oldS = "" then
                    return Refused "bad args: expected {path, old, new} with a non-empty old"
                else
                    let real = ToolAccess.canonical path // operate on the resolved path `within` validated (see ToolAccess.canonical)

                    if not (ToolAccess.within access.writes real) then
                        return Refused "not permitted: path is outside the allowed writes"
                    elif not (File.Exists real) then
                        return Returned [ Text "(no such file)" ]
                    else
                        try
                            let text = File.ReadAllText real
                            // count non-overlapping occurrences; require EXACTLY one, so an edit is never ambiguous.
                            let occurrences = (text.Length - text.Replace(oldS, "").Length) / oldS.Length

                            if occurrences = 0 then
                                return Returned [ Text "(no change: the old text was not found)" ]
                            elif occurrences > 1 then
                                return
                                    Returned
                                        [ Text(
                                              sprintf
                                                  "(no change: the old text appears %d times — not unique; include more surrounding context)"
                                                  occurrences
                                          ) ]
                            else
                                File.WriteAllText(real, text.Replace(oldS, newS))
                                return Returned [ Text(sprintf "edited %s (1 replacement)" path) ]
                        with ex ->
                            return Returned [ Text("(edit failed: " + ex.Message + ")") ]
            }

    // ---- run: a shell command (UNCONFINED — the OS sandbox is set aside; the ToolAccess is advisory here) ----
    // Three forms, one tool: `run` sync OR session.
    //   sync     {command [, cwd]}                  → wait via the resolved shell, one bounded Returned outcome (search / net / text / sequencing).
    //   session  {command, interactive:true [, cwd]} → open a long / interactive process; returns its id at once; its
    //                                                  output streams back as Input (coalesced). A long task is one you don't write to.
    //   write    {session, input}                   → write to a session's stdin, verbatim.
    //   close    {session, close:true}              → close (cancel) a session.

    let run (access: ToolAccess) (shell: string) (shellArgs: string list) : ToolRegistry.Handler =
        let shellProg, shellArgv = Exec.resolveShell shell shellArgs // resolve once at build time; the same shell for sync + session

        fun args ->
            task {
                let session = argStrict "session" args
                let command = argStrict "command" args // object-only: a bare shell command starting with '{' (a brace group) is never misread as JSON

                if session <> "" then
                    // operate on an existing session — never silently swallow an accompanying command
                    if command <> "" then
                        return Refused "ambiguous: name a session OR give a command, not both"
                    elif argBool "close" args then
                        return Sessions.closeSession session
                    else
                        let input = argStrict "input" args

                        if input = "" then
                            return Refused "expected {session, input} (verbatim) or {session, close:true}"
                        else
                            return! Sessions.writeSession access.timeout session input
                elif command = "" then
                    return
                        Refused
                            "bad args: expected {command} (sync), {command, interactive:true} (session), or {session, input|close} (write/close)"
                elif argBool "interactive" args then
                    return Sessions.openSession shellProg shellArgv (argStrict "cwd" args) command // non-blocking; output returns as Input
                else
                    return! Exec.run access shellProg (shellArgv @ [ command ]) (argStrict "cwd" args)
            }


    // ---- provisioning: owner tool access → registry entries, each validated against the store ----

    // Build the registry entries for the owner's tool access config. Each entry's ToolAccess is validated (the store is never
    // exposed through fs tools); an invalid or unknown entry is skipped with a warning rather than failing the loop's startup. A duplicate
    // tool name keeps the first. Returns (entries, warnings).
    let provision
        (storeDir: string)
        (blobs: BlobStore)
        (toolAccess: ToolAccessConfig list)
        : Map<string, ToolDefinition * ToolRegistry.Handler> * string list =
        let warnings = ResizeArray<string>()

        let entry name desc schema h : string * (ToolDefinition * ToolRegistry.Handler) =
            name,
            ({ tool = ToolName name
               description = desc
               schema = schema },
             h)

        let entriesFor (g: ToolAccessConfig) : (string * (ToolDefinition * ToolRegistry.Handler)) list =
            let access: ToolAccess =
                { reads = g.reads
                  writes = g.writes
                  timeout = TimeSpan.FromSeconds g.timeoutSec }

            match ToolAccess.validate storeDir access with
            | Error e ->
                warnings.Add(sprintf "tool '%s' refused: %s" g.kind e)
                []
            | Ok access ->
                match g.kind with
                | "fs" ->
                    [ entry
                          "fs_read"
                          "Read a file in the allowed workspace. args: {\"path\": \"...\"} (or just the path), optional {\"offset\": 1-based first line, \"limit\": max lines} for a slice. Returns its text, or the image."
                          (Some
                              """{"type":"object","properties":{"path":{"type":"string","description":"path within the allowed workspace"},"offset":{"type":"integer","description":"1-based first line"},"limit":{"type":"integer","description":"max lines"}},"required":["path"]}""")
                          (fsRead blobs access)
                      entry
                          "fs_write"
                          "Write a file in the allowed workspace, creating it or overwriting it whole. args: {\"path\": \"...\", \"content\": \"...\"}. (To change part of an existing file, fs_edit a snippet instead.)"
                          (Some
                              """{"type":"object","properties":{"path":{"type":"string"},"content":{"type":"string"}},"required":["path","content"]}""")
                          (fsWrite access)
                      entry
                          "fs_edit"
                          "Replace an exact, unique snippet in a file in the allowed workspace. args: {\"path\": \"...\", \"old\": \"...\", \"new\": \"...\"}. The old text must occur exactly once."
                          (Some
                              """{"type":"object","properties":{"path":{"type":"string"},"old":{"type":"string","description":"the exact, unique snippet to replace"},"new":{"type":"string","description":"its replacement"}},"required":["path","old","new"]}""")
                          (fsEdit access) ]
                | "run" ->
                    // The OS sandbox is not built, so `run` cannot be confined IN-PROCESS — a spawned command has
                    // this process's full privileges and can reach the store, voiding the whole boundary. So it is
                    // OFF by default and registers ONLY on an explicit `unconfined: true` opt-in (the owner, on
                    // their own hardware, accepting arbitrary code execution). Default: skipped, never a silent gun.
                    if not g.unconfined then
                        warnings.Add
                            "tool 'run' skipped — it cannot be confined in-process (no OS sandbox yet); set \"unconfined\": true to register it anyway, only on a machine where you accept arbitrary code execution that can reach the store"

                        []
                    else
                        warnings.Add
                            "tool 'run' registered UNCONFINED (you opted in) — its reads/writes are NOT enforced; a command it runs has this process's full privileges and can reach the store"

                        [ entry
                              "run"
                              "Run a shell command (UNCONFINED — no OS sandbox; the owner opted in). Covers search / network / processes / text / sequencing. Sync: {\"command\": \"a && b | c\"} waits and returns the bounded output. For a long or interactive process, open a SESSION: {\"command\": \"...\", \"interactive\": true} returns an id at once and streams output as it arrives; write to it with {\"session\": \"id\", \"input\": \"...\"} (verbatim) and close it with {\"session\": \"id\", \"close\": true}. An optional \"cwd\" sets the working directory."
                              (Some
                                  """{"type":"object","properties":{"command":{"type":"string","description":"shell command; sync by default, or opens a session with interactive:true"},"interactive":{"type":"boolean","description":"open a non-blocking session instead of blocking"},"session":{"type":"string","description":"an open session id to write to or close"},"input":{"type":"string","description":"verbatim input for the named session"},"close":{"type":"boolean","description":"close the named session"},"cwd":{"type":"string","description":"working directory"}}}""")
                              (run access g.shell g.shellArgs) ]
                | other ->
                    warnings.Add(sprintf "unknown tool kind '%s' — skipped" other)
                    []

        let entries =
            (Map.empty, toolAccess |> List.collect entriesFor)
            ||> List.fold (fun m (name, v) ->
                if Map.containsKey name m then
                    warnings.Add(sprintf "tool '%s' already provisioned — keeping the first" name)
                    m
                else
                    Map.add name v m)

        entries, List.ofSeq warnings
