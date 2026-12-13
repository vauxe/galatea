namespace Galatea.Engine

open System.Threading
open System.Threading.Tasks
open Galatea.Core

type HookRequest =
    {
        hostEnv: Map<string, string>
        cwd: string
        call: ToolCall
        timeoutMs: int option
    }

[<RequireQualifiedAccess>]
type HookOutcome =
    | Allow of feedback: string
    | Block of reason: string
    | Warn of reason: string

module Hooks =
    open System
    open System.IO
    open System.Text.Json
    open System.Text.RegularExpressions
    open JsonPrimitives

    let private limit = 64 * 1024

    let private payload (req: HookRequest) (output: ToolOutput option) =
        writeBytes (fun w ->
            str w "event" (if output.IsSome then "post_tool_use" else "pre_tool_use")
            str w "toolName" req.call.name
            str w "callId" req.call.id
            str w "cwd" req.cwd
            w.WritePropertyName "args"
            w.WriteRawValue req.call.args

            match output with
            | None -> ()
            | Some result ->
                flag w "isError" result.isError
                str w "output" result.content)

    let private matches (toolName: string) (rule: HookRule) =
        match rule.matcher with
        | None -> true
        | Some pattern ->
            Regex.IsMatch(
                toolName,
                pattern,
                RegexOptions.NonBacktracking ||| RegexOptions.CultureInvariant,
                TimeSpan.FromMilliseconds 250.
            )

    let private run (rules: HookRule list) (req: HookRequest) (output: ToolOutput option) (ct: CancellationToken) =
        task {
            ct.ThrowIfCancellationRequested()

            let reject =
                if output.IsSome then
                    HookOutcome.Warn
                else
                    HookOutcome.Block

            let stdin = lazy (payload req output)
            use feedback = new MemoryStream()
            let encoding = Process.outputEncoding
            let mutable remaining = rules
            let mutable failure = None

            let decode (bytes: byte[]) =
                encoding.GetString(bytes, 0, Process.utf8PrefixLength bytes bytes.Length)

            let append (text: string) =
                let separator = if feedback.Length > 0L then 1 else 0
                let available = limit - int feedback.Length - separator

                if available > 0 && text.Length > 0 then
                    let bytes = encoding.GetBytes text
                    let count = Process.utf8PrefixLength bytes (min available bytes.Length)

                    if count > 0 then
                        if separator > 0 then
                            feedback.WriteByte 10uy

                        feedback.Write(bytes, 0, count)

            try
                while failure.IsNone && not remaining.IsEmpty do
                    let rule = remaining.Head
                    remaining <- remaining.Tail

                    if matches req.call.name rule then
                        let command =
                            {
                                command = rule.command
                                args = rule.args
                                env = req.hostEnv
                                cwd = req.cwd
                                stdin = stdin.Value
                                timeoutMs = defaultArg req.timeoutMs 15000
                                maxOutputBytes = limit
                            }

                        let! result = Process.runDirect command ct
                        ct.ThrowIfCancellationRequested()

                        match result with
                        | Error reason -> failure <- Some reason
                        | Ok ran when ran.exitCode <> 0 ->
                            let stderr = decode ran.stderr

                            let detail =
                                if String.IsNullOrWhiteSpace stderr then
                                    decode ran.stdout
                                else
                                    stderr

                            failure <- Some $"Hook {rule.command} exited {ran.exitCode}. {detail.Trim()}"
                        | Ok ran -> append ((decode ran.stdout).Trim())

                return
                    match failure with
                    | Some reason -> reject reason
                    | None -> HookOutcome.Allow(encoding.GetString(feedback.GetBuffer(), 0, int feedback.Length))
            with
            | :? OperationCanceledException when not ct.IsCancellationRequested -> return reject "Hook cancelled."
            | :? ArgumentException
            | :? RegexMatchTimeoutException
            | :? JsonException
            | :? InvalidOperationException
            | :? NotSupportedException as ex -> return reject ex.Message
        }

    let runPreToolUse (config: AppConfig) request ct =
        run config.preToolUseHooks request None ct

    let runPostToolUse (config: AppConfig) request output ct =
        run config.postToolUseHooks request (Some output) ct
