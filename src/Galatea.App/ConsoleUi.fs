namespace Galatea.App

open System.Text.Json
open Galatea.Core
open Galatea.Runtime

// Console UI: display output to stdout, with runtime-origin Notice rendered distinctly. render is pure so the
// interpretation is testable without a console.
module ConsoleUi =

    // A runtime-origin status line. A closed match over Notice, so a new case must be rendered here.
    let render (n: Notice) : string =
        match n with
        | ModelUnavailable detail -> "the model is unavailable — " + detail
        | InputRefused detail -> "input refused — " + detail
        | FrameOverflowed overflow ->
            sprintf
                "the standing frame does not fit (%d required, %d available)"
                overflow.requiredChars
                overflow.budgetChars

    let deliveryLine (SemanticSeq sequence) (text: string) =
        JsonSerializer.Serialize {| sequence = sequence; text = text |}

    // Console output is downstream of the semantic commit. Provider deltas remain internal until the reply is accepted;
    // each JSONL record is unambiguous even when model text contains newlines or reply-like strings; sequence is the
    // stable idempotency key for redirected or machine-consumed output.
    let create () : Ui =
        { deliver = fun sequence text -> task { printfn "%s" (deliveryLine sequence text) }
          stream = ignore
          notify =
            fun n ->
                task {
                    eprintfn "[%s]" (render n) // bracketed on stderr: clearly the runtime, not the model
                } }
