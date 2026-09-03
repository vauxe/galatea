module Galatea.Mcp.ClaudeCode

open System
open System.Collections.Concurrent
open System.Diagnostics
open System.IO
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea.Mcp

// Exposes the owner's installed Claude Code CLI through `claude` and `claude_reply` MCP tools. The server neither
// authenticates nor impersonates; its output remains an external tool result, not Galatea's model.

// In-flight `claude` processes, so a clean shutdown (stdin EOF) can kill any still running rather than orphan them.
let private live = ConcurrentDictionary<int, Process>()

let private prefixScalars count (text: string) =
    let mutable offset = 0
    let mutable seen = 0

    while offset < text.Length && seen < max 0 count do
        let scalar = Rune.GetRuneAt(text, offset)
        offset <- offset + scalar.Utf16SequenceLength
        seen <- seen + 1

    text.Substring(0, offset)

// Resolve the Claude Code binary. GALATEA_CLAUDE_BIN overrides the path (owner-provisioned, like a keyEnv name — the
// adapter hardcodes nothing); otherwise "claude" on PATH.
let private claudeBin () =
    match Environment.GetEnvironmentVariable "GALATEA_CLAUDE_BIN" with
    | null
    | "" -> "claude"
    | p -> p

// Per-call wall-clock bound for a `claude` subprocess (transport hygiene, like the `run` timeout — not a
// cognition ceiling): a runaway or client-abandoned delegation is killed rather than left to burn quota forever.
// GALATEA_CLAUDE_TIMEOUT_SECONDS overrides; default 600s (generous, since agent tasks legitimately run long).
let private timeoutSeconds () =
    match Environment.GetEnvironmentVariable "GALATEA_CLAUDE_TIMEOUT_SECONDS" with
    | null
    | "" -> 600
    | s ->
        match Int32.TryParse s with
        | true, n when n > 0 -> n
        | _ -> 600

let private capture (label: string) (stream: Stream) (ct: CancellationToken) : Task<string> =
    task {
        use value = new MemoryStream 8192
        let buffer = Array.zeroCreate<byte> 8192
        let mutable total = 0
        let mutable reading = true

        while reading do
            let! count = stream.ReadAsync(buffer.AsMemory(), ct)

            if count = 0 then
                reading <- false
            elif count > Server.MaxMessageBytes - total then
                raise (InvalidDataException(sprintf "claude %s exceeds %d bytes" label Server.MaxMessageBytes))
            else
                value.Write(buffer, 0, count)
                total <- total + count

        try
            return UTF8Encoding(false, true).GetString(value.GetBuffer(), 0, total)
        with :? DecoderFallbackException as error ->
            return raise (InvalidDataException(sprintf "claude %s is not valid UTF-8" label, error))
    }

// Run `claude -p --output-format json` once and capture (exitCode, stdout, stderr). Galatea bounds piped prompts at
// decimal 10 MB; stdin also avoids the platform's much smaller argv limit. The child has its own redirected stdin,
// never this server's JSON-RPC stream. All three pipes are serviced concurrently, and a timeout kills the process tree.
let private runClaude
    (extraArgs: string list)
    (prompt: string)
    (cwd: string option)
    (cancellationToken: CancellationToken)
    : Task<int * string * string * string> =
    task {
        let promptBytes = UTF8Encoding(false, true).GetBytes prompt

        if promptBytes.Length > 10_000_000 then
            invalidArg (nameof prompt) "Galatea bounds Claude Code piped input at 10 MB."

        let resolvedCwd =
            match cwd with
            | Some value when not (String.IsNullOrWhiteSpace value) -> Path.GetFullPath value
            | Some _ -> invalidArg (nameof cwd) "Claude Code cwd must be non-blank when provided."
            | None -> Path.GetFullPath Environment.CurrentDirectory

        let timeoutSec = timeoutSeconds ()

        let psi =
            ProcessStartInfo(
                claudeBin (),
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            )

        psi.ArgumentList.Add "-p"
        psi.ArgumentList.Add "--output-format"
        psi.ArgumentList.Add "json"

        for a in extraArgs do
            psi.ArgumentList.Add a

        psi.WorkingDirectory <- resolvedCwd

        let p = new Process(StartInfo = psi)

        if not (p.Start()) then
            p.Dispose()
            failwith "claude process did not start"

        let mutable registered = false
        let mutable provenExited = false
        let ioTasks = ResizeArray<Task>()

        let stopAndJoin () =
            task {
                try
                    try
                        p.StandardInput.Close()
                    with _ ->
                        ()

                    if not p.HasExited then
                        p.Kill true

                    do! p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds 5.0)
                    provenExited <- true

                    if ioTasks.Count > 0 then
                        try
                            do! Task.WhenAll(ioTasks.ToArray()).WaitAsync(TimeSpan.FromSeconds 5.0)
                        with _ ->
                            () // exit proves quiescence; pipe failures remain the original tool failure

                    return None
                with error ->
                    return Some error
            }

        try
            try
                live[p.Id] <- p
                registered <- true

                use timeout = new CancellationTokenSource(TimeSpan.FromSeconds(float timeoutSec))

                use cancellation =
                    CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token)

                let inputT =
                    task {
                        try
                            do! p.StandardInput.BaseStream.WriteAsync(promptBytes.AsMemory(), cancellation.Token)
                            do! p.StandardInput.BaseStream.FlushAsync cancellation.Token
                        finally
                            p.StandardInput.Close()
                    }

                let outT = capture "stdout" p.StandardOutput.BaseStream cancellation.Token
                let errT = capture "stderr" p.StandardError.BaseStream cancellation.Token
                let exitT = p.WaitForExitAsync()
                let cancelledT = Task.Delay(Timeout.InfiniteTimeSpan, cancellation.Token)

                ioTasks.Add(inputT :> Task)
                ioTasks.Add(outT :> Task)
                ioTasks.Add(errT :> Task)

                let mutable watches: Task list =
                    [ exitT; inputT :> Task; outT :> Task; errT :> Task; cancelledT ]

                let mutable stopped = false
                let mutable failure: exn option = None

                while not stopped && failure.IsNone do
                    let! completed = Task.WhenAny watches

                    if obj.ReferenceEquals(completed, cancelledT) || completed.IsCanceled then
                        failure <-
                            Some(
                                if timeout.IsCancellationRequested && not cancellationToken.IsCancellationRequested then
                                    TimeoutException(sprintf "claude timed out after %ds" timeoutSec)
                                else
                                    OperationCanceledException(cancellationToken)
                            )
                    elif completed.IsFaulted then
                        failure <-
                            completed.Exception
                            |> Option.ofObj
                            |> Option.map _.GetBaseException()
                            |> Option.orElseWith (fun () ->
                                Some(InvalidOperationException "faulted task had no exception"))
                    elif obj.ReferenceEquals(completed, exitT) then
                        stopped <- true
                        provenExited <- true
                    else
                        watches <-
                            watches
                            |> List.filter (fun candidate -> not (obj.ReferenceEquals(candidate, completed)))

                match failure with
                | Some error -> return raise error
                | None ->
                    do! Task.WhenAll(ioTasks.ToArray())
                    return p.ExitCode, outT.Result, errT.Result, resolvedCwd
            with error ->
                match! stopAndJoin () with
                | None -> return raise error
                | Some cleanup ->
                    return
                        raise (
                            Server.IndeterminateExecution(
                                "claude subprocess stop could not be proven",
                                AggregateException(error, cleanup)
                            )
                        )
        finally
            if not provenExited then
                try
                    provenExited <- p.HasExited
                with _ ->
                    ()

            if provenExited then
                if registered then
                    live.TryRemove p.Id |> ignore

                p.Dispose()
    }

// The fields of `claude --output-format json`'s single result object that matter here. Parsed ONCE (not via repeated
// independent parses); `is_error` is read because the CLI can report a failure WITH exit code 0 (e.g. max-messages) — the
// server must not surface that as a success.
type private ClaudeResult =
    { result: string option
      sessionId: string
      isError: bool
      errors: string list }

let private isErrorSubtype =
    function
    | "error_during_execution"
    | "error_max_turns"
    | "error_max_budget_usd"
    | "error_max_structured_output_retries" -> true
    | _ -> false

let private parseResult (s: string) : Result<ClaudeResult, string> =
    try
        use d = JsonDocument.Parse s
        let r = d.RootElement

        let requiredString (name: string) =
            match r.TryGetProperty name with
            | true, value when value.ValueKind = JsonValueKind.String ->
                match value.GetString() |> Option.ofObj with
                | Some text -> Ok text
                | None -> Error(sprintf "string field '%s' was null" name)
            | _ -> Error(sprintf "missing string field '%s'" name)

        let requiredBool (name: string) =
            match r.TryGetProperty name with
            | true, value when value.ValueKind = JsonValueKind.True -> Ok true
            | true, value when value.ValueKind = JsonValueKind.False -> Ok false
            | _ -> Error(sprintf "missing boolean field '%s'" name)

        let requiredSubtype = requiredString "subtype"

        let optionalResult =
            match r.TryGetProperty "result" with
            | false, _ -> Ok None
            | true, value when value.ValueKind = JsonValueKind.Null -> Ok None
            | true, value when value.ValueKind = JsonValueKind.String ->
                match value.GetString() |> Option.ofObj with
                | Some text -> Ok(Some text)
                | None -> Error "field 'result' was null"
            | _ -> Error "field 'result' must be a string when present"

        let errors =
            match r.TryGetProperty "errors" with
            | false, _ -> Ok None
            | true, value when value.ValueKind = JsonValueKind.Array ->
                let values = value.EnumerateArray() |> Seq.toList

                if values |> List.forall (fun item -> item.ValueKind = JsonValueKind.String) then
                    let strings = values |> List.map (_.GetString() >> Option.ofObj)

                    if strings |> List.forall Option.isSome then
                        Ok(Some(strings |> List.choose id))
                    else
                        Error "field 'errors' must contain only strings"
                else
                    Error "field 'errors' must contain only strings"
            | _ -> Error "field 'errors' must be an array when present"

        if r.ValueKind <> JsonValueKind.Object then
            Error "root must be an object"
        else
            match
                requiredString "type",
                requiredSubtype,
                requiredString "session_id",
                requiredBool "is_error",
                optionalResult,
                errors
            with
            | Ok "result", Ok "success", Ok sessionId, Ok isError, Ok(Some result), Ok None when
                not (String.IsNullOrWhiteSpace sessionId)
                ->
                Ok
                    { result = Some result
                      sessionId = sessionId
                      isError = isError
                      errors = [] }
            | Ok "result", Ok subtype, Ok sessionId, Ok true, Ok None, Ok(Some errors) when
                not (String.IsNullOrWhiteSpace sessionId) && isErrorSubtype subtype
                ->
                Ok
                    { result = None
                      sessionId = sessionId
                      isError = true
                      errors = errors }
            | Ok kind, _, _, _, _, _ when kind <> "result" -> Error "field 'type' must be 'result'"
            | _, _, Ok sessionId, _, _, _ when String.IsNullOrWhiteSpace sessionId ->
                Error "field 'session_id' must be non-blank"
            | Error reason, _, _, _, _, _
            | _, Error reason, _, _, _, _
            | _, _, Error reason, _, _, _
            | _, _, _, Error reason, _, _
            | _, _, _, _, Error reason, _
            | _, _, _, _, _, Error reason -> Error reason
            | _ -> Error "result discriminant or payload was contradictory"
    with
    | :? JsonException as error -> Error("invalid JSON: " + error.Message)
    | :? InvalidOperationException -> Error "root must be an object"

// Map a claude run to result parts. Failure = a non-zero exit OR the CLI's own is_error; either RAISES (→ the server's
// honest isError result), never a fabricated success. The session id is kept recoverable even on failure, so the caller
// can `claude_reply` to retry. Success → the assistant text + a `session_id: <id>` part.
let private toParts (code: int, out: string, err: string, cwd: string) : Server.Part list =
    let fail parsed =
        let primary =
            match parsed with
            | Some value when value.result |> Option.exists (String.IsNullOrWhiteSpace >> not) -> value.result.Value
            | Some value when not (List.isEmpty value.errors) -> String.concat "; " value.errors
            | _ ->
                let e = err.Trim()
                if e <> "" then e else out.Trim()

        let primary = prefixScalars 2000 primary

        let coordinates =
            parsed
            |> Option.map (fun value -> sprintf " [session_id: %s]" value.sessionId)
            |> Option.defaultValue ""
            |> fun session -> session + sprintf " [cwd: %s]" cwd

        let isError = parsed |> Option.exists _.isError
        failwithf "claude failed (exit %d%s): %s%s" code (if isError then ", is_error" else "") primary coordinates

    match parseResult out with
    | Error reason when code = 0 -> failwithf "claude --output-format json was malformed: %s [cwd: %s]" reason cwd
    | Error _ -> fail None
    | Ok parsed when code <> 0 || parsed.isError -> fail (Some parsed)
    | Ok parsed ->
        [ Server.Text parsed.result.Value
          Server.Text(sprintf "\nsession_id: %s" parsed.sessionId)
          Server.Text(sprintf "\ncwd: %s" cwd) ]

let private argStr (args: JsonElement) (name: string) : string option =
    match args.ValueKind with
    | JsonValueKind.Object ->
        match args.TryGetProperty name with
        | true, v when v.ValueKind = JsonValueKind.String -> v.GetString() |> Option.ofObj
        | _ -> None
    | _ -> None

let private claudeTool: Server.Tool =
    { name = "claude"
      description =
        "Delegate a task to a Claude Code agent (one-shot). It runs with whatever your local `claude` is logged into. "
        + "Returns its final answer plus `session_id` and `cwd` lines to pass to `claude_reply` to continue the same "
        + "conversation. args: {\"prompt\": \"...\", \"cwd\"?: \"<working directory>\"}."
      inputSchema =
        {| ``type`` = "object"
           properties =
            {| prompt =
                {| ``type`` = "string"
                   description = "The task or question for Claude Code." |}
               cwd =
                {| ``type`` = "string"
                   description = "Optional working directory to run in." |} |}
           required = [| "prompt" |] |}
      run =
        fun args ct ->
            task {
                match argStr args "prompt" with
                | None
                | Some "" -> return failwith "missing required arg: prompt"
                | Some prompt ->
                    let! r = runClaude [] prompt (argStr args "cwd") ct
                    return toParts r
            } }

let private replyTool: Server.Tool =
    { name = "claude_reply"
      description =
        "Continue a Claude Code session started by `claude`. args: {\"session_id\": \"<from a prior claude call>\", "
        + "\"prompt\": \"...\", \"cwd\": \"<cwd from the prior call>\"}."
      inputSchema =
        {| ``type`` = "object"
           properties =
            {| session_id =
                {| ``type`` = "string"
                   description = "The session id returned by a prior `claude` call." |}
               prompt =
                {| ``type`` = "string"
                   description = "The next message for the resumed session." |}
               cwd =
                {| ``type`` = "string"
                   description = "Working directory returned by the prior claude or claude_reply call." |} |}
           required = [| "session_id"; "prompt"; "cwd" |] |}
      run =
        fun args ct ->
            task {
                match argStr args "session_id", argStr args "prompt", argStr args "cwd" with
                | (None | Some ""), _, _ -> return failwith "missing required arg: session_id"
                | _, (None | Some ""), _ -> return failwith "missing required arg: prompt"
                | _, _, (None | Some "") -> return failwith "missing required arg: cwd"
                | Some sid, Some prompt, Some cwd ->
                    let! r = runClaude [ "--resume"; sid ] prompt (Some cwd) ct
                    return toParts r
            } }

[<EntryPoint>]
let main _ =
    (Server.serve "galatea-claude-code" [ claudeTool; replyTool ]).GetAwaiter().GetResult()

    let mutable allStopped = true

    for kv in live do
        try
            if not kv.Value.HasExited then
                kv.Value.Kill true

            if kv.Value.WaitForExit 5000 then
                live.TryRemove kv.Key |> ignore
                kv.Value.Dispose()
            else
                allStopped <- false
        with _ ->
            allStopped <- false

    if allStopped then 0 else 1
