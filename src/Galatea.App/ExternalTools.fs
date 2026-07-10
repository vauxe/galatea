namespace Galatea.App

open System
open System.Text.Json
open Galatea.Core

// Owner-provisioned local process reach. `run` is explicit and unconfined until an OS sandbox exists; path-string
// filesystem tools are intentionally absent because they cannot enforce a capability boundary honestly.
module ExternalTools =

    // ---- arg parsing: run accepts a JSON object only ----

    // Read one field without treating a bare command as structured arguments.
    let private field (name: string) (Args a) : string =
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
        else
            ""

    let private arg name args = field name args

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

    // ---- run: a shell command (UNCONFINED — the OS sandbox is set aside; the ToolAccess is advisory here) ----
    // Three forms, one tool: `run` sync OR session.
    //   sync     {command [, cwd]}                  → wait via the resolved shell; the loop admits the result against its real frame.
    //   session  {command, interactive:true [, cwd]} → open a long / interactive process; returns its id at once; its
    //                                                  output streams back as Input (coalesced). A long task is one you don't write to.
    //   write    {session, input}                   → write to a session's stdin, verbatim.
    //   close    {session, close:true}              → close (cancel) a session.

    let run (allowSessions: bool) (access: ToolAccess) (shell: string) (shellArgs: string list) : ToolRegistry.Handler =
        let shellProg, shellArgv = Exec.resolveShell shell shellArgs // resolve once at build time; the same shell for sync + session

        fun args ->
            task {
                let session = arg "session" args
                let command = arg "command" args // object-only: a bare shell command starting with '{' (a brace group) is never misread as JSON

                if session <> "" && not allowSessions then
                    return ToolOutcome.refused "session_unavailable" "sessions are unavailable in this runtime"
                elif session <> "" then
                    // operate on an existing session — never silently swallow an accompanying command
                    if command <> "" then
                        return ToolOutcome.refused "invalid_args" "name a session or give a command, not both"
                    elif argBool "close" args then
                        return Sessions.closeSession session
                    else
                        let input = arg "input" args

                        if input = "" then
                            return
                                ToolOutcome.refused
                                    "invalid_args"
                                    "expected {session, input} (verbatim) or {session, close:true}"
                        else
                            return! Sessions.writeSession access.timeout session input
                elif command = "" then
                    return
                        ToolOutcome.refused
                            "invalid_args"
                            "expected {command}, {command, interactive:true}, or {session, input|close}"
                elif argBool "interactive" args && not allowSessions then
                    return ToolOutcome.refused "session_unavailable" "sessions are unavailable in this runtime"
                elif argBool "interactive" args then
                    return Sessions.openSession shellProg shellArgv (arg "cwd" args) command // non-blocking; output returns as Input
                else
                    return! Exec.run access shellProg (shellArgv @ [ command ]) (arg "cwd" args)
            }


    // ---- provisioning: owner-selected tool access → registry entries ----

    // Build the explicitly owner-trusted process entries. Unsupported capability kinds stay visible as warnings.
    let provisionWithSessions
        (allowSessions: bool)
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
            match g.kind with
            | "run" ->
                let access = { timeout = TimeSpan.FromSeconds g.timeoutSec }

                // No OS sandbox exists, so only an explicit owner opt-in can expose the process adapter.
                if not g.unconfined then
                    warnings.Add
                        "tool 'run' skipped — it cannot be confined in-process (no OS sandbox yet); set \"unconfined\": true to register it anyway, only on a machine where you accept arbitrary code execution that can reach the store"

                    []
                else
                    warnings.Add
                        "tool 'run' registered UNCONFINED (you opted in) — it has no filesystem restriction; a command it runs has this process's full privileges and can reach the store"

                    [ entry
                          "run"
                          "Run a shell command (UNCONFINED — no OS sandbox; the owner opted in). Covers search / network / processes / text / sequencing. Sync: {\"command\": \"a && b | c\"} waits for the result. For a long or interactive process, open a SESSION: {\"command\": \"...\", \"interactive\": true} returns an id at once and streams output as it arrives; write to it with {\"session\": \"id\", \"input\": \"...\"} (verbatim) and close it with {\"session\": \"id\", \"close\": true}. An optional \"cwd\" sets the working directory."
                          (Some
                              """{"type":"object","properties":{"command":{"type":"string","description":"shell command; sync by default, or opens a session with interactive:true"},"interactive":{"type":"boolean","description":"open a non-blocking session instead of blocking"},"session":{"type":"string","description":"an open session id to write to or close"},"input":{"type":"string","description":"verbatim input for the named session"},"close":{"type":"boolean","description":"close the named session"},"cwd":{"type":"string","description":"working directory"}}}""")
                          (run allowSessions access g.shell g.shellArgs) ]
            | other ->
                warnings.Add(sprintf "tool kind '%s' is unavailable without an enforcing boundary — skipped" other)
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

    let provision toolAccess = provisionWithSessions true toolAccess
