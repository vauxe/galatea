namespace Galatea.App.Tools

open System
open System.ComponentModel
open System.IO
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea.Agent
open Galatea.App.Common

type HookCommand =
    {
        matcher: string option
        command: string
        timeoutMs: int
    }

type HooksConfiguration =
    {
        preToolUse: HookCommand list
        postToolUse: HookCommand list
        stop: HookCommand list
    }

[<RequireQualifiedAccess>]
type internal HookEvent =
    | PreToolUse of session: SessionId * workdir: string option * call: ToolCall
    | PostToolUse of session: SessionId * workdir: string option * call: ToolCall * outcome: Outcome
    | Stop of session: SessionId * workdir: string option * text: string

[<RequireQualifiedAccess>]
type internal HookOutcome =
    | Continue of string option
    | Block of string

module HooksConfiguration =
    let empty =
        {
            preToolUse = []
            postToolUse = []
            stop = []
        }

module internal HookMatcher =
    let matches (matcher: string option) toolName =
        match matcher with
        | None -> true
        | Some pattern ->
            pattern.Split '|'
            |> Array.exists (fun segment -> Permissions.glob false (segment.Trim()) toolName)

module internal HookRunner =
    let private maximumOutputBytes = 65_536

    let private outcomeFields outcome =
        let reason kind text =
            dict [ "kind", box kind; "text", box text ]

        match outcome with
        | Outcome.Returned parts ->
            let content =
                parts
                |> List.choose (function
                    | Part.Text text -> Some(dict [ "type", box "text"; "text", box text ])
                    | Part.TodoList items ->
                        Some(dict [ "type", box "text"; "text", box (TodoItem.confirmation items) ])
                    | Part.Image(FileRef path, mediaType) ->
                        Some(dict [ "type", box "image"; "path", box path; "media_type", box mediaType ])
                    | Part.Saved(FileRef path, preview) ->
                        Some(dict [ "type", box "saved"; "path", box path; "preview", box preview ])
                    | Part.Diff _ -> None)

            dict [ "kind", box "returned"; "parts", box content ]
        | Outcome.Failed text -> reason "failed" text
        | Outcome.Denied text -> reason "denied" text
        | Outcome.Unknown text -> reason "unknown" text
        | Outcome.Cancelled -> dict [ "kind", box "cancelled" ]

    let payload event =
        let tool (call: ToolCall) =
            let input =
                match StrictJson.parseElement "tool input" call.arguments with
                | Ok value -> box value
                | Error _ -> box call.arguments

            [ "tool_name", box call.name; "tool_input", input ]

        let name, SessionId session, workdir, fields =
            match event with
            | HookEvent.PreToolUse(session, workdir, call) -> "pre_tool_use", session, workdir, tool call
            | HookEvent.PostToolUse(session, workdir, call, outcome) ->
                "post_tool_use", session, workdir, tool call @ [ "outcome", box (outcomeFields outcome) ]
            | HookEvent.Stop(session, workdir, text) -> "stop", session, workdir, [ "assistant_text", box text ]

        [ "event", box name; "session_id", box session; "workdir", box workdir ]
        @ fields
        |> dict
        |> JsonSerializer.Serialize

    let decide code (output: string) =
        let text = output.Trim()

        match code with
        | 0 -> HookOutcome.Continue(if text = "" then None else Some text)
        | 2 -> HookOutcome.Block(if text = "" then "Blocked by hook." else text)
        | _ -> HookOutcome.Continue None

    let private capture (stream: Stream) (cancellation: CancellationToken) =
        task {
            let retained = Array.zeroCreate<byte> maximumOutputBytes
            let buffer = Array.zeroCreate<byte> 8192
            let mutable length = 0
            let mutable reading = true

            while reading do
                let! count = stream.ReadAsync(buffer.AsMemory(), cancellation)
                let keep = min count (retained.Length - length)
                Array.Copy(buffer, 0, retained, length, keep)
                length <- length + keep
                reading <- count <> 0

            let decoder = Encoding.UTF8.GetDecoder()
            let chars = Array.zeroCreate<char>(Encoding.UTF8.GetMaxCharCount length)

            let count =
                decoder.GetChars(retained, 0, length, chars, 0, (length < maximumOutputBytes))

            return String(chars, 0, count)
        }

    let private send (input: byte array) (stream: Stream) (cancellation: CancellationToken) =
        task {
            use stream = stream

            try
                do! stream.WriteAsync(input.AsMemory(), cancellation)
                do! stream.FlushAsync cancellation
            // A hook can return before reading all of its input.
            with :? IOException ->
                ()
        }

    let private run armTimeout setsid workdir input hook (cancellation: CancellationToken) =
        task {
            use deadline = CancellationTokenSource.CreateLinkedTokenSource cancellation
            armTimeout hook.timeoutMs deadline

            try
                deadline.Token.ThrowIfCancellationRequested()

                let launched =
                    ShellProcess.launch
                        {
                            program = "/bin/sh"
                            arguments = [ "-c"; hook.command ]
                            hostWorkingDirectory = defaultArg workdir "/"
                            keepEnvironment = None
                            additionalEnvironment = []
                            setsid = setsid
                            seccomp = None
                        }

                try
                    let output = capture launched.stdout deadline.Token
                    let writing = send input launched.stdin deadline.Token

                    let exchange =
                        Task.WhenAll [| writing :> Task; output :> Task; launched.completion :> Task |]

                    exchange.ContinueWith(
                        (fun (finished: Task) -> finished.Exception |> ignore),
                        TaskContinuationOptions.OnlyOnFaulted
                    )
                    |> ignore

                    do! exchange.WaitAsync deadline.Token
                    deadline.Token.ThrowIfCancellationRequested()
                    let! exitCode = launched.completion
                    let! text = output

                    return
                        match exitCode with
                        | Ok code -> decide code text
                        | Error _ -> HookOutcome.Continue None
                finally
                    launched.release ()
            with
            | :? OperationCanceledException when
                deadline.IsCancellationRequested && not cancellation.IsCancellationRequested
                ->
                return HookOutcome.Continue None
            | :? Win32Exception as failure when setsid.IsSome ->
                return HookOutcome.Block("Could not launch hook with setsid: " + failure.Message)
            | :? IOException
            | :? Win32Exception
            | :? UnauthorizedAccessException
            | :? NotSupportedException
            | :? TimeoutException -> return HookOutcome.Continue None
        }

    let createWithLauncher isExecutable armTimeout config event (cancellation: CancellationToken) =
        let workdir, selected =
            match event with
            | HookEvent.PreToolUse(_, workdir, call) ->
                workdir,
                config.preToolUse
                |> List.filter (fun hook -> HookMatcher.matches hook.matcher call.name)
            | HookEvent.PostToolUse(_, workdir, call, _) ->
                workdir,
                config.postToolUse
                |> List.filter (fun hook -> HookMatcher.matches hook.matcher call.name)
            | HookEvent.Stop(_, workdir, _) -> workdir, config.stop

        let rec runHooks setsid input feedback =
            function
            | _ when cancellation.IsCancellationRequested -> Task.FromCanceled<HookOutcome>(cancellation)
            | [] ->
                feedback
                |> List.rev
                |> function
                    | [] -> HookOutcome.Continue None
                    | lines -> HookOutcome.Continue(Some(String.concat "\n" lines))
                |> Task.FromResult
            | hook :: rest ->
                task {
                    match! run armTimeout setsid workdir input hook cancellation with
                    | HookOutcome.Block _ as outcome -> return outcome
                    | HookOutcome.Continue text ->
                        let feedback =
                            match text with
                            | Some line -> line :: feedback
                            | None -> feedback

                        return! runHooks setsid input feedback rest
                }

        match selected with
        | [] -> Task.FromResult(HookOutcome.Continue None)
        | _ when cancellation.IsCancellationRequested -> Task.FromCanceled<HookOutcome>(cancellation)
        | _ ->
            let launcher =
                if OperatingSystem.IsLinux() then
                    ExecutionEnvironment.resolveSetsid isExecutable |> Result.map Some
                else
                    Ok None

            match launcher with
            | Error reason -> Task.FromResult(HookOutcome.Block reason)
            | Ok setsid -> runHooks setsid (Encoding.UTF8.GetBytes(payload event)) [] selected

    let createWithTimeout armTimeout =
        createWithLauncher HostFilePath.linuxExecutable armTimeout


    let create config =
        createWithTimeout (fun (ms: int) (source: CancellationTokenSource) -> source.CancelAfter ms) config

    let stop config (session: Session) text cancellation =
        task {
            match! create config (HookEvent.Stop(session.id, session.settings.directory, text)) cancellation with
            | HookOutcome.Continue _ -> return Ok()
            | HookOutcome.Block reason -> return Error reason
        }

    let decorate config (adapter: ToolAdapter) =
        { adapter with
            run =
                fun context arguments cancellation ->
                    task {
                        let call =
                            {
                                id = ""
                                name = adapter.spec.name
                                arguments = arguments
                            }

                        let run event = create config event cancellation

                        match! run (HookEvent.PreToolUse(context.session, context.directory, call)) with
                        | HookOutcome.Block reason ->
                            return
                                {
                                    outcome = Outcome.Denied reason
                                    facts =
                                        if adapter.kind = ToolKind.Shell then
                                            Some(TaskFacts.Shell(None, false))
                                        else
                                            None
                                }
                        | HookOutcome.Continue _ ->
                            cancellation.ThrowIfCancellationRequested()
                            let! outcome = adapter.run context arguments cancellation

                            let! post =
                                run (HookEvent.PostToolUse(context.session, context.directory, call, outcome.outcome))

                            cancellation.ThrowIfCancellationRequested()

                            let text =
                                match post with
                                | HookOutcome.Continue text -> text
                                | HookOutcome.Block reason -> Some reason

                            return
                                match text, outcome.outcome with
                                | Some text, Outcome.Returned parts ->
                                    { outcome with
                                        outcome = Outcome.Returned(parts @ [ Part.Text("\n[Hook feedback]\n" + text) ])
                                    }
                                | Some text, Outcome.Failed reason ->
                                    { outcome with
                                        outcome = Outcome.Failed(reason + "\n[Hook feedback]\n" + text)
                                    }
                                | _ -> outcome
                    }
        }
