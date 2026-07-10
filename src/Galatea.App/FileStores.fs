namespace Galatea.App

open System
open System.Globalization
open System.IO
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

// Windows scanners/indexers can briefly open a newly fsynced temp file before its atomic promotion. Retry only the
// sharing/lock violations that are known to be transient; every other IO failure keeps its original fail-fast behavior.
module internal AtomicFile =

    let private transientSharingViolation (ex: IOException) =
        let win32Code = ex.HResult &&& 0xFFFF
        OperatingSystem.IsWindows() && (win32Code = 32 || win32Code = 33)

    let private move (overwrite: bool) (source: string) (target: string) =
        let rec attempt (remaining: int) (delayMs: int) =
            try
                File.Move(source, target, overwrite)
            with :? IOException as ex when remaining > 0 && transientSharingViolation ex ->
                System.Threading.Thread.Sleep delayMs
                attempt (remaining - 1) (min 100 (delayMs * 2))

        attempt 8 10 // at most 550 ms of bounded backoff

    let create source target = move false source target
    let replace source target = move true source target

// Wall-clock time — stamps memory createdAt and due wake times.
module SystemClock =
    let create () : Clock =
        { now = fun () -> Instant(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) }

// Compute pacing: a minimum interval (ms) between model steps — slows scheduled wake model calls, never forbids
// it (and never bounds the NUMBER of steps, only their rate, so an arbitrarily long task still runs). 0 = off.
module Pace =
    let minInterval (clock: Clock) (ms: int64) : unit -> Task<unit> =
        if ms <= 0L then
            fun () -> Task.FromResult()
        else
            let last = ref 0L

            fun () ->
                task {
                    let (Instant now) = clock.now ()
                    let wait = last.Value + ms - now

                    if wait > 0L then
                        do! Task.Delay(int (min wait (int64 Int32.MaxValue)))

                    let (Instant t) = clock.now ()
                    last.Value <- t
                }

// Content-addressed blob store for input media: bytes named by their SHA-256 under blobs/; only the small
// BlobRef enters the ledger / State. Content-addressing gives free dedup and idempotent writes. Durable (fsync)
// before the referencing event is journaled, so replay never points at absent bytes.
module FileBlobStore =

    let private blobDir (dir: string) = Path.Combine(dir, "blobs")

    let private hashOf (bytes: byte[]) = Format.hex bytes

    let private sameBytes (path: string) (bytes: byte[]) =
        if not (File.Exists path) then
            false
        else
            try
                let info = FileInfo path

                if info.Length <> int64 bytes.Length then
                    false
                else
                    use fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)
                    let buffer = Array.zeroCreate<byte> 81920
                    let mutable offset = 0
                    let mutable same = true

                    while same && offset < bytes.Length do
                        let wanted = min buffer.Length (bytes.Length - offset)
                        let read = fs.Read(buffer, 0, wanted)

                        if read <> wanted then
                            same <- false
                        else
                            let mutable i = 0

                            while same && i < read do
                                if buffer.[i] <> bytes.[offset + i] then
                                    same <- false

                                i <- i + 1

                            offset <- offset + read

                    same && offset = bytes.Length
            with
            | :? IOException
            | :? UnauthorizedAccessException -> false

    let private writeDurable (dir: string) (path: string) (bytes: byte[]) =
        let tmp =
            Path.Combine(dir, "." + Path.GetFileName path + "." + Guid.NewGuid().ToString "N" + ".tmp")

        try
            let writeTemp () =
                use fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None)
                fs.Write(bytes, 0, bytes.Length)
                fs.Flush true

            writeTemp ()
            AtomicFile.replace tmp path
        with _ ->
            if File.Exists tmp then
                try
                    File.Delete tmp
                with _ ->
                    ()

            reraise ()

    let create (dir: string) : BlobStore =
        let blobs = blobDir dir
        Directory.CreateDirectory blobs |> ignore

        { put =
            fun mediaType bytes ->
                task {
                    let hash = hashOf bytes
                    let path = Path.Combine(blobs, hash)

                    if not (sameBytes path bytes) then
                        writeDurable blobs path bytes

                    return { hash = hash; mediaType = mediaType }
                }
          get =
            fun hash ->
                if not (Format.isBlobHash hash) then
                    Task.FromResult None
                else
                    let path = Path.Combine(blobs, hash)

                    Task.FromResult(
                        if File.Exists path then
                            Some(File.ReadAllBytes path)
                        else
                            None
                    ) }

// File-backed Memory: one human-legible markdown file per item under memory/. Lossless — the runtime NEVER evicts;
// Retire removes the active item; the ledger keeps the history. readAll provides full memory visibility, and the
// model reaches memory deterministically through the recall built-in.
module FileMemory =

    let private memDir (dir: string) = Path.Combine(dir, "memory")

    // The reserved, well-known name of the standing self-entry — pinned by invariant, furnished like any pinned
    // entry (never a scope tag, never a relevance guess). The writer and reader both go through this id so they
    // always agree.
    let profileId = MemoryId "profile"

    let idMaxLength = 80
    let idPattern = sprintf "^[A-Za-z0-9_-]{1,%d}$" idMaxLength
    let idInvalidCharPattern = "[^A-Za-z0-9_-]"
    let private validIdMessage = "memory id must match " + idPattern

    let private validIdChar c =
        'A' <= c && c <= 'Z'
        || 'a' <= c && c <= 'z'
        || '0' <= c && c <= '9'
        || c = '_'
        || c = '-'

    let private validIdText (id: string) =
        not (isNull id)
        && id.Length >= 1
        && id.Length <= idMaxLength
        && id |> Seq.forall validIdChar

    let private parseId (raw: string) : Result<MemoryId, string> =
        if validIdText raw then
            Ok(MemoryId raw)
        else
            Error validIdMessage

    let private requireId (MemoryId id) =
        if validIdText id then
            id
        else
            invalidArg "id" validIdMessage

    let private parseLong s =
        match Int64.TryParse(s: string) with
        | true, v -> v
        | _ -> 0L

    let private bodyOf (parts: Part list) =
        parts
        |> List.choose (function
            | Text t -> Some t
            | _ -> None)
        |> String.concat "\n"

    let private imagesOf (parts: Part list) =
        parts
        |> List.choose (function
            | Image b -> Some b
            | _ -> None)

    // Serialize an item to markdown: a scalar frontmatter block (+ optional images:) + the text as the body.
    let toMarkdown (it: MemoryItem) : string =
        let (MemoryId id) = it.id
        let (Instant c) = it.createdAt
        let images = imagesOf it.content

        String.concat
            "\n"
            ([ "---"; "id: " + id; "createdAt: " + c.ToString CultureInfo.InvariantCulture ]
             @ (if it.pinned then [ "pinned: true" ] else [])
             @ (if List.isEmpty images then
                    []
                else
                    [ "images: "
                      + (images |> List.map (fun b -> b.hash + " " + b.mediaType) |> String.concat ", ") ])
             @ [ "---"; bodyOf it.content ])

    // Parse a markdown item back. Frontmatter is between the first two --- fences; the body (which may itself
    // contain ---) is everything after the closing fence, so content is never mangled.
    let ofMarkdown (text: string) : MemoryItem =
        // Split on '\n' WITHOUT normalizing CRLF: any trailing '\r' stays on the line, so a body authored with \r\n
        // round-trips VERBATIM (lossless, and the identical-content no-op holds). Frontmatter values are .Trim()'d
        // below, and the fence match is CR-tolerant, so this only preserves the body — never mangles parsing.
        let lines = text.Split '\n'
        let close = 1 + (lines.[1..] |> Array.findIndex (fun l -> l = "---" || l = "---\r")) // index of the closing fence

        let front =
            lines.[1 .. close - 1]
            |> Array.choose (fun l ->
                match l.IndexOf ':' with
                | i when i > 0 -> Some(l.Substring(0, i).Trim(), l.Substring(i + 1).Trim())
                | _ -> None)
            |> Map.ofArray

        let get k =
            Map.tryFind k front |> Option.defaultValue ""

        let body = lines.[close + 1 ..] |> String.concat "\n"

        let images =
            match Map.tryFind "images" front with
            | Some s when s <> "" ->
                s.Split ','
                |> Array.toList
                |> List.choose (fun part ->
                    match part.Trim().Split ' ' with
                    | [| h; mt |] when h <> "" -> Some(Image { hash = h; mediaType = mt })
                    | _ -> None)
            | _ -> []

        let id =
            match parseId (get "id") with
            | Ok id -> id
            | Error reason -> failwith reason

        { id = id
          content = (if body = "" then [] else [ Text body ]) @ images
          createdAt = Instant(parseLong (get "createdAt"))
          pinned = id = profileId || get "pinned" = "true" }

    // A content-addressed id: identical content → identical id, so an at-least-once redrive of the same Remember is
    // an idempotent no-op (the ledger still keeps every occurrence). 16 hex = 64 bits, ample at the expected scale.
    let private idOf (content: Part list) : MemoryId =
        let material =
            bodyOf content
            + "\n"
            + (imagesOf content
               |> List.map (fun b -> b.hash + " " + b.mediaType)
               |> String.concat ",")

        MemoryId((Format.hex (Text.Encoding.UTF8.GetBytes material)).Substring(0, 16))

    let private fileOf (dir: string) id =
        Path.Combine(memDir dir, requireId id + ".md")

    let private readItem (path: string) =
        try
            Some(ofMarkdown (File.ReadAllText path))
        with _ ->
            None

    // All stored items, oldest first. A single unreadable file is skipped — one corrupt memory must not hide
    // the rest.
    let private items (dir: string) : MemoryItem list =
        let d = memDir dir

        if not (Directory.Exists d) then
            []
        else
            Directory.GetFiles(d, "*.md")
            |> Array.choose (fun f ->
                try
                    Some(ofMarkdown (File.ReadAllText f))
                with ex ->
                    eprintfn "galatea: skipping unreadable memory %s (%s)" (Path.GetFileName f) ex.Message
                    None)
            |> Array.sortBy (fun i ->
                let (Instant c) = i.createdAt in
                let (MemoryId id) = i.id in
                c, id) // tiebreak by (content-addressed) id: deterministic order even when two memories share a millisecond (unstable sort + fs-order GetFiles)
            |> List.ofArray

    let private writeDurable (path: string) (text: string) =
        use fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None)
        let bytes = Text.Encoding.UTF8.GetBytes text
        fs.Write(bytes, 0, bytes.Length)
        fs.Flush true // a formed memory is durable before the referencing event is journaled

    // Strict JSON-object field readers for current memory edits.
    // Bare strings are not memory-edit schema; they stay a convention for other inward tools that explicitly use it.
    let private jsonObjectStringOpt (name: string) (raw: string) : string option =
        try
            use d = System.Text.Json.JsonDocument.Parse raw

            if d.RootElement.ValueKind <> Text.Json.JsonValueKind.Object then
                None
            else
                match d.RootElement.TryGetProperty name with
                | true, v when v.ValueKind = Text.Json.JsonValueKind.String -> Some(v.GetString())
                | _ -> None
        with _ ->
            None

    let private jsonObjectIdOpt (raw: string) : Result<MemoryId option, string> =
        try
            use d = System.Text.Json.JsonDocument.Parse raw

            if d.RootElement.ValueKind <> Text.Json.JsonValueKind.Object then
                Ok None
            else
                match d.RootElement.TryGetProperty "id" with
                | false, _ -> Ok None
                | true, v when v.ValueKind = Text.Json.JsonValueKind.String ->
                    parseId (v.GetString()) |> Result.map Some
                | _ -> Error validIdMessage
        with _ ->
            Ok None

    let private jsonBoolOpt (name: string) (raw: string) : bool option =
        try
            use d = System.Text.Json.JsonDocument.Parse raw

            if d.RootElement.ValueKind <> Text.Json.JsonValueKind.Object then
                None
            else
                match d.RootElement.TryGetProperty name with
                | true, v when v.ValueKind = Text.Json.JsonValueKind.True -> Some true
                | true, v when v.ValueKind = Text.Json.JsonValueKind.False -> Some false
                | _ -> None
        with _ ->
            None

    // Parse a current memory-edit tool call into a MemoryEdit — the ONE definition, shared by the live tool handlers
    // (BuiltinTools.memoryAndWakeTools) and the ledger-replay rebuild (foldEdits), so they can never drift.
    // None = not a memory edit, or empty/invalid args (the handler messages that into its "(... needs ...)" message).
    let parseEditOf (tool: string) (rawArgs: string) : Result<MemoryEdit, string> option =
        match tool with
        | "remember" ->
            match jsonObjectStringOpt "content" rawArgs with
            | None
            | Some "" -> None
            | Some c ->
                match jsonObjectIdOpt rawArgs with
                | Error reason -> Some(Error reason)
                | Ok(Some id) -> Some(Ok(Set(Some id, Text c :: Format.imagesField rawArgs, jsonBoolOpt "pin" rawArgs)))
                | Ok None -> Some(Ok(Set(None, Text c :: Format.imagesField rawArgs, jsonBoolOpt "pin" rawArgs)))
        | "retire" ->
            match jsonObjectIdOpt rawArgs with
            | Ok(Some id) -> Some(Ok(Retire id))
            | Ok None -> None
            | Error reason -> Some(Error reason)
        | _ -> None

    type private FoldState =
        { current: Map<string, MemoryItem>
          pendingEdits: Map<ToolCallId, MemoryEdit> // edits whose ToolCall has folded but whose committing ToolResolved has not, keyed by ToolCallId
          profileEdited: bool }

    let private applyCommit (state: FoldState) (ts: int64) (edit: MemoryEdit) : FoldState =
        match edit with
        | Set(idOpt, content, pinOpt) ->
            let id = idOpt |> Option.defaultValue (idOf content)
            let (MemoryId key) = id
            let existing = Map.tryFind key state.current

            let pin =
                if id = profileId then
                    true
                else
                    pinOpt
                    |> Option.defaultValue (existing |> Option.map (fun e -> e.pinned) |> Option.defaultValue false)

            match idOpt, existing with
            | None, Some _ -> state // content-addressed duplicate → the first stamp stands (idempotent redrive)
            | _, Some e when e.content = content && e.pinned = pin -> state // identical upsert → no re-stamp
            | _ ->
                { state with
                    current =
                        Map.add
                            key
                            { id = id
                              content = content
                              createdAt = Instant ts
                              pinned = pin }
                            state.current
                    profileEdited = state.profileEdited || id = profileId }
        | Retire id ->
            let (MemoryId key) = id

            { state with
                current = Map.remove key state.current
                profileEdited = state.profileEdited || id = profileId }

    let private sortedCurrent (current: Map<string, MemoryItem>) : MemoryItem list =
        current
        |> Map.toList
        |> List.map snd
        |> List.sortBy (fun i ->
            let (Instant c) = i.createdAt in
            let (MemoryId id) = i.id in
            c, id)

    let private foldEditState (events: (int64 * Event) list) : MemoryItem list * bool =
        let initial =
            { current = Map.empty
              pendingEdits = Map.empty
              profileEdited = false }

        let final =
            (initial, events)
            ||> List.fold (fun state (ts, ev) ->
                match ev with
                | Reply(parts, _) ->
                    let pending =
                        (state.pendingEdits, parts)
                        ||> List.fold (fun pending part ->
                            match part with
                            | ToolCall(cid, ToolName t, Args a) ->
                                match parseEditOf t a with
                                | Some(Ok edit) -> Map.add cid edit pending
                                | Some(Error _) -> pending
                                | None -> pending
                            | _ -> pending)

                    { state with pendingEdits = pending }
                | ToolResolved(cid, Returned _) ->
                    let edit = Map.tryFind cid state.pendingEdits

                    let state =
                        { state with
                            pendingEdits = Map.remove cid state.pendingEdits }

                    match edit with
                    | Some edit -> applyCommit state ts edit
                    | None -> state
                | ToolResolved(cid, Refused _) ->
                    { state with
                        pendingEdits = Map.remove cid state.pendingEdits }
                | _ -> state)

        sortedCurrent final.current, final.profileEdited

    // Replay the ledger's successful memory edits into the expected current memory set. A ToolCall is only intent; the commit is
    // the matching ToolResolved(Returned ...), stamped by the ledger's commit time. A content-addressed Set remains
    // idempotent-first; an id-carrying Set upserts in place; Retire removes. Failed/refused calls never become current memory.
    let foldEdits (events: (int64 * Event) list) : MemoryItem list = foldEditState events |> fst

    let private quarantineMemoryFile (dir: string) (path: string) : string =
        let qdir = Path.Combine(memDir dir, "unreconciled")
        Directory.CreateDirectory qdir |> ignore
        let name = Path.GetFileName path
        let stem = Path.GetFileNameWithoutExtension name
        let ext = Path.GetExtension name

        let rec target n =
            let candidate =
                if n = 0 then
                    Path.Combine(qdir, name)
                else
                    Path.Combine(qdir, sprintf "%s.%d%s" stem n ext)

            if File.Exists candidate then target (n + 1) else candidate

        File.Move(path, target 0)
        name

    // Reconcile memory/ against the ledger: the files are the current memory set, the ledger is the edit history, so a
    // missing, corrupt, or drifted ledger-backed item is repaired by replaying its edit calls, and any extra file is moved
    // out of the current set. Before the first successful profile edit, a parseable profile.md is already current.
    // Returns
    // (repaired ids, unreconciled filenames): unreconciled = a memory/*.md file that is not current,
    // preserved under memory/unreconciled/ — the caller surfaces it loudly, never letting it remain silently current.
    // The caller runs this unconditionally at boot; it only WRITES on a discrepancy, so a clean boot repairs nothing.
    // It replays from genesis each boot — bounding that read with a memory snapshot/watermark is a future refinement.
    let reconcile (dir: string) (events: (int64 * Event) list) : string list * string list =
        let expected, profileEditedInLedger = foldEditState events

        let currentProfile =
            if profileEditedInLedger then
                None
            else
                match readItem (fileOf dir profileId) with
                | Some item when item.id = profileId -> Some item
                | _ -> None

        let expectedHeads =
            match currentProfile with
            | Some profile -> expected @ [ profile ]
            | None -> expected

        let expectedFiles =
            expectedHeads
            |> List.map (fun it -> Path.GetFileName(fileOf dir it.id))
            |> Set.ofList

        let agreesWith (expected: MemoryItem) (path: string) =
            match readItem path with
            | Some current ->
                current.id = expected.id
                && current.content = expected.content
                && current.createdAt = expected.createdAt
                && current.pinned = expected.pinned
            | None -> false

        let repaired =
            [ for it in expectedHeads do
                  let path = fileOf dir it.id

                  if not (agreesWith it path) then
                      writeDurable path (toMarkdown it)
                      yield let (MemoryId id) = it.id in id ]

        let unreconciled =
            let d = memDir dir

            if not (Directory.Exists d) then
                []
            else
                Directory.GetFiles(d, "*.md")
                |> Array.choose (fun f ->
                    let name = Path.GetFileName f

                    if expectedFiles.Contains name then
                        None
                    else
                        Some(quarantineMemoryFile dir f))
                |> List.ofArray

        repaired, unreconciled

    // Read every pinned entry as raw content parts, oldest-first — the furnisher's source ([] when none is pinned).
    // The reserved "profile" entry renders without a header (the standing self-entry by invariant); other pinned
    // entries carry their bracketed id. Loud, not silent-empty: a present-but-corrupt profile file must not read as
    // "no profile yet" (fabricated emptiness) — it surfaces a notice.
    let readPinned (dir: string) : Part list =
        let d = memDir dir

        if not (Directory.Exists d) then
            []
        else
            Directory.GetFiles(d, "*.md")
            |> Array.choose (fun f ->
                try
                    let it = ofMarkdown (File.ReadAllText f)
                    if it.pinned then Some it else None
                with _ ->
                    if Path.GetFileName f = "profile.md" then
                        Some
                            { id = profileId
                              content =
                                [ Text
                                      "[profile file unreadable — possible corruption; recall scope:history to recover its edits]" ]
                              createdAt = Instant 0L
                              pinned = true }
                    else
                        None)
            |> Array.sortBy (fun i ->
                let (Instant c) = i.createdAt in
                let (MemoryId id) = i.id in
                c, id)
            |> Array.toList
            |> List.mapi (fun i it ->
                let header =
                    if it.id = profileId then
                        []
                    else
                        [ Text(sprintf "[%s] " (let (MemoryId id) = it.id in id)) ]

                (if i = 0 then [] else [ Text "\n" ]) @ header @ it.content)
            |> List.concat

    // Seed the INITIAL profile from owner-provided text — written ONCE, iff none exists yet, so a later genesis
    // attempt never clobbers a profile the model authored through remember. Goes through the same toMarkdown format the
    // reader expects, so seed and reader stay in lockstep. The model owns it thereafter (editing the seed cannot rewrite
    // it). A blank seed writes nothing; an absent or empty starting profile is honestly empty until updated.
    let seedProfile (dir: string) (clock: Clock) (text: string) : unit =
        let path = fileOf dir profileId

        if not (File.Exists path) && not (String.IsNullOrWhiteSpace text) then
            Directory.CreateDirectory(memDir dir) |> ignore
            let (Instant ms) = clock.now ()

            let item =
                { id = profileId
                  content = [ Text text ]
                  createdAt = Instant ms
                  pinned = true }

            writeDurable path (toMarkdown item)

    let create (dir: string) (clock: Clock) : Memory =
        Directory.CreateDirectory(memDir dir) |> ignore

        { remember =
            fun edit ->
                task {
                    match edit with
                    | Set(idOpt, content, pinOpt) ->
                        // upsert, mirroring applyCommit exactly (live writer and ledger replay must agree).
                        // Content-addressed (no id): identical content already kept → a redrive is a no-op; the
                        // lossless ledger still records every occurrence. Id-carrying: SUPERSEDED IN PLACE, idempotent
                        // on identical content+pin; a real change re-stamps createdAt to now.
                        let id = idOpt |> Option.defaultValue (idOf content)
                        let path = fileOf dir id
                        let existing = readItem path

                        let pin =
                            if id = profileId then
                                true
                            else
                                pinOpt
                                |> Option.defaultValue (
                                    existing |> Option.map (fun e -> e.pinned) |> Option.defaultValue false
                                )

                        let unchanged =
                            match idOpt, existing with
                            | None, Some _ -> true
                            | _, Some e -> e.content = content && e.pinned = pin
                            | _ -> false

                        if unchanged then
                            ()
                        else
                            let (Instant ms) = clock.now ()

                            writeDurable
                                path
                                (toMarkdown
                                    { id = id
                                      content = content
                                      createdAt = Instant ms
                                      pinned = pin })
                    | Retire id ->
                        // Retire removes the active item (and its pin with it). The ledger keeps the history.
                        File.Delete(fileOf dir id)
                }
          readAll = fun () -> Task.FromResult(items dir) }
