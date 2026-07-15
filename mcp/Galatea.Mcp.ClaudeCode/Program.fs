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

// Exposes the owner-authenticated Claude Code CLI through `claude` and `claude_reply` MCP tools. The server neither
// authenticates nor impersonates; its output remains an external tool result, not Galatea's model.

// In-flight `claude` processes, so a clean shutdown (stdin EOF) can kill any still running rather than orphan them.
let private live = ConcurrentDictionary<int, Process>()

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

let private capture (label: string) (stream: Stream) : Task<Result<string, string>> =
    task {
        use value = new MemoryStream 8192
        let buffer = Array.zeroCreate<byte> 8192
        let mutable total = 0
        let mutable overflow = false
        let mutable reading = true

        while reading do
            let! count = stream.ReadAsync(buffer.AsMemory())

            if count = 0 then
                reading <- false
            elif not overflow && count > Server.MaxMessageBytes - total then
                overflow <- true
            elif not overflow then
                value.Write(buffer, 0, count)
                total <- total + count

        if overflow then
            return Error(sprintf "claude %s exceeds %d bytes" label Server.MaxMessageBytes)
        else
            try
                return Ok(UTF8Encoding(false, true).GetString(value.GetBuffer(), 0, total))
            with :? DecoderFallbackException ->
                return Error(sprintf "claude %s is not valid UTF-8" label)
    }

// Run `claude -p ... --output-format json <prompt>` once and capture (exitCode, stdout, stderr). The prompt and any
// extra flags (e.g. --resume <id>) are argv items passed without a shell, so nothing is interpolated into a command
// line. The child's stdin is redirected and closed at once: it must NOT share THIS server's stdin (the JSON-RPC input
// stream) — else `claude` would block on it or steal protocol bytes. stdout/stderr are read concurrently to avoid a
// full-pipe deadlock; a timeout kills the whole process tree.
let private runClaude (extraArgs: string list) (prompt: string) (cwd: string option) : Task<int * string * string> =
    task {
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

        psi.ArgumentList.Add prompt

        match cwd with
        | Some d when d <> "" -> psi.WorkingDirectory <- d
        | _ -> ()

        use p = new Process(StartInfo = psi)
        p.Start() |> ignore
        live[p.Id] <- p
        // EOF the child's stdin → it uses the argv prompt and never touches ours (the JSON-RPC input stream)
        let _ =
            try
                p.StandardInput.Close()
            with _ ->
                ()

        use cts =
            new CancellationTokenSource(TimeSpan.FromSeconds(float (timeoutSeconds ())))

        let outT = capture "stdout" p.StandardOutput.BaseStream
        let errT = capture "stderr" p.StandardError.BaseStream

        try
            try
                do! p.WaitForExitAsync cts.Token
            with :? OperationCanceledException ->
                let _ =
                    try
                        p.Kill true
                    with _ ->
                        ()

                try
                    do! Task.WhenAll [| outT :> Task; errT :> Task |]
                with _ ->
                    ()

                failwithf "claude timed out after %ds (killed)" (timeoutSeconds ())

            do! Task.WhenAll [| outT :> Task; errT :> Task |]
            let capturedOut = outT.Result
            let capturedErr = errT.Result

            match capturedOut, capturedErr with
            | Error error, _
            | _, Error error -> return failwith error
            | Ok out, Ok err -> return p.ExitCode, out, err
        finally
            live.TryRemove p.Id |> ignore
    }

// The fields of `claude --output-format json`'s single result object that matter here. Parsed ONCE (not via repeated
// independent parses); `is_error` is read because the CLI can report a failure WITH exit code 0 (e.g. max-messages) — the
// server must not surface that as a success.
type private ClaudeResult =
    { result: string option
      sessionId: string option
      isError: bool }

let private parseResult (s: string) : ClaudeResult =
    try
        use d = JsonDocument.Parse s
        let r = d.RootElement

        let str (name: string) =
            match r.TryGetProperty name with
            | true, v when v.ValueKind = JsonValueKind.String -> Some(v.GetString())
            | _ -> None

        let isErr =
            match r.TryGetProperty "is_error" with
            | true, v when v.ValueKind = JsonValueKind.True -> true
            | _ -> false

        { result = str "result"
          sessionId = str "session_id"
          isError = isErr }
    with _ ->
        { result = None
          sessionId = None
          isError = false }

// Map a claude run to result parts. Failure = a non-zero exit OR the CLI's own is_error; either RAISES (→ the server's
// honest isError result), never a fabricated success. The session id is kept recoverable even on failure, so the caller
// can `claude_reply` to retry. Success → the assistant text + a `session_id: <id>` part.
let private toParts (code: int, out: string, err: string) : Server.Part list =
    let parsed = parseResult out

    if code <> 0 || parsed.isError then
        let primary =
            match parsed.result with
            | Some r when r <> "" -> r
            | _ ->
                let e = err.Trim()
                if e <> "" then e else out.Trim()

        let primary =
            if primary.Length > 2000 then
                primary.Substring(0, 2000)
            else
                primary

        let session =
            match parsed.sessionId with
            | Some s -> sprintf " [session_id: %s]" s
            | None -> ""

        failwithf "claude failed (exit %d%s): %s%s" code (if parsed.isError then ", is_error" else "") primary session
    else
        let text =
            match parsed.result with
            | Some r -> r
            | None -> out.Trim() // an unexpected shape: surface the raw output rather than fabricate

        [ yield Server.Text text
          match parsed.sessionId with
          | Some sid -> yield Server.Text(sprintf "\nsession_id: %s" sid) // leading newline: the parts render glued otherwise
          | None -> () ]

let private argStr (args: JsonElement) (name: string) : string option =
    match args.ValueKind with
    | JsonValueKind.Object ->
        match args.TryGetProperty name with
        | true, v when v.ValueKind = JsonValueKind.String -> Some(v.GetString())
        | _ -> None
    | _ -> None

let private claudeTool: Server.Tool =
    { name = "claude"
      description =
        "Delegate a task to a Claude Code agent (one-shot). It runs with whatever your local `claude` is logged into. "
        + "Returns its final answer plus a `session_id: <id>` line you can pass to `claude_reply` to continue the same "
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
        fun args ->
            task {
                match argStr args "prompt" with
                | None
                | Some "" -> return failwith "missing required arg: prompt"
                | Some prompt ->
                    let! r = runClaude [] prompt (argStr args "cwd")
                    return toParts r
            } }

let private replyTool: Server.Tool =
    { name = "claude_reply"
      description =
        "Continue a Claude Code session started by `claude`. args: {\"session_id\": \"<from a prior claude call>\", "
        + "\"prompt\": \"...\", \"cwd\"?: \"<working directory>\"}."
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
                   description = "Optional working directory to run in." |} |}
           required = [| "session_id"; "prompt" |] |}
      run =
        fun args ->
            task {
                match argStr args "session_id", argStr args "prompt" with
                | (None | Some ""), _ -> return failwith "missing required arg: session_id"
                | _, (None | Some "") -> return failwith "missing required arg: prompt"
                | Some sid, Some prompt ->
                    let! r = runClaude [ "--resume"; sid ] prompt (argStr args "cwd")
                    return toParts r
            } }

[<EntryPoint>]
let main _ =
    (Server.serve "galatea-claude-code" [ claudeTool; replyTool ]).GetAwaiter().GetResult()

    for kv in live do
        try
            kv.Value.Kill true
        with _ ->
            () // shutdown (stdin EOF): kill any claude still in flight rather than orphan it

    0
