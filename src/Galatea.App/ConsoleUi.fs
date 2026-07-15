namespace Galatea.App

open System.Text.Json
open System.Threading.Channels
open Galatea.Core
open Galatea.Runtime

// Console output: display replies to stdout, with runtime notices rendered distinctly. render is pure so the
// interpretation is testable without a console.
module ConsoleUi =

    let createInbox capacity =
        if capacity <= 0 then
            invalidArg "capacity" "console ingress capacity must be positive"

        let options = BoundedChannelOptions(capacity)
        options.SingleReader <- true
        options.SingleWriter <- true
        options.FullMode <- BoundedChannelFullMode.Wait
        Channel.CreateBounded<AuthenticatedInput>(options)

    // A runtime-origin status line. A closed match over RuntimeNotice, so a new case must be rendered here.
    let render (n: RuntimeNotice) : string =
        match n with
        | ModelUnavailable detail -> "the model is unavailable — " + detail
        | InputRefused detail -> "input refused — " + detail
        | EffectBlocked(ToolCallId(SemanticSeq sequence, index), detail) ->
            sprintf "effect %d:%d is blocked — %s" sequence index detail
        | CadenceLimitReached limit -> sprintf "cadence limit reached — %d actions completed" limit
        | FrameOverflowed overflow ->
            sprintf
                "the standing frame does not fit (required %d, available %d; UTF-16-based charge units)"
                overflow.requiredCodeUnits
                overflow.budgetCodeUnits

    let deliveryLine (SemanticSeq sequence) (text: string) =
        JsonSerializer.Serialize {| sequence = sequence; text = text |}

    // Console output is downstream of the semantic commit. Provider deltas remain internal until the reply is accepted;
    // each JSONL record is unambiguous even when model text contains newlines or reply-like strings; sequence is the
    // stable idempotency key for redirected or machine-consumed output.
    let create () : OutputSink =
        { deliver = fun sequence text -> task { printfn "%s" (deliveryLine sequence text) }
          notify =
            fun n ->
                task {
                    eprintfn "[%s]" (render n) // bracketed on stderr: clearly the runtime, not the model
                } }
