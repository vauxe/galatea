namespace Galatea.App

open Galatea.Core

// Console UI: display output to stdout, with runtime-origin Notice rendered distinctly. render is pure so the
// interpretation is testable without a console.
module ConsoleUi =

    // A runtime-origin status line. A closed match over Notice, so a new case must be rendered here.
    let render (n: Notice) : string =
        match n with
        | ModelUnavailable -> "the model is unreachable right now — no reply this message"

    // Stateful only across one reply's surfacing: `stream` prints text deltas live (no newline) and marks the line open;
    // `express` then just closes the line (a newline) since the deltas already showed the words. A non-streaming model
    // never calls `stream`, so `express` prints the whole reply as before. Single-writer loop ⇒ no concurrent surfacing.
    let create () : Ui =
        let mutable streaming = false

        let closeLine () =
            if streaming then
                (printfn ""
                 streaming <- false) // close an open streamed line with a newline

        { display =
            fun s ->
                task {
                    if streaming then
                        closeLine () // the deltas already showed `s`; just close the line
                    else
                        printfn "%s" s
                }
          stream =
            fun delta ->
                (printf "%s" delta
                 streaming <- true)
          notify =
            fun n ->
                task {
                    closeLine () // close any open streamed line first
                    eprintfn "[%s]" (render n) // bracketed on stderr: clearly the runtime, not the model
                } }
