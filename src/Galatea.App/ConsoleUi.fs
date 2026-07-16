namespace Galatea.App

open System.Text.Json
open System.Threading
open System.Threading.Channels
open Galatea.Core
open Galatea.Runtime

// Console output: display replies to stdout, with runtime notices rendered distinctly. render is pure so the
// interpretation is testable without a console.
module ConsoleUi =

    type Inbox =
        private
            { channel: Channel<AuthenticatedInput>
              gate: obj
              mutable accepting: bool
              mutable enqueuing: bool }

    let createInbox capacity =
        if capacity <= 0 then
            invalidArg "capacity" "console ingress capacity must be positive"

        let options = BoundedChannelOptions(capacity)
        options.SingleReader <- true
        options.SingleWriter <- true
        options.FullMode <- BoundedChannelFullMode.Wait

        { channel = Channel.CreateBounded<AuthenticatedInput>(options)
          gate = obj ()
          accepting = true
          enqueuing = false }

    let reader inbox = inbox.channel.Reader

    // The one console producer registers before it can wait on a full channel. Shutdown closes registration first,
    // then waits for that producer to observe acceptance or explicit refusal before the process can exit.
    let enqueue inbox onRefused input =
        task {
            let registered =
                lock inbox.gate (fun () ->
                    if inbox.accepting then
                        if inbox.enqueuing then
                            invalidOp "console inbox supports one producer"

                        inbox.enqueuing <- true
                        true
                    else
                        false)

            if not registered then
                onRefused input
                return false
            else
                try
                    try
                        do! inbox.channel.Writer.WriteAsync(input).AsTask()
                        return true
                    with :? ChannelClosedException ->
                        onRefused input
                        return false
                finally
                    lock inbox.gate (fun () ->
                        inbox.enqueuing <- false
                        Monitor.PulseAll inbox.gate)
        }

    let complete inbox =
        lock inbox.gate (fun () ->
            inbox.accepting <- false
            inbox.channel.Writer.TryComplete() |> ignore)

    let closeAndDrainInbox inbox =
        complete inbox

        lock inbox.gate (fun () ->
            while inbox.enqueuing do
                Monitor.Wait inbox.gate |> ignore)

        let pending = ResizeArray<AuthenticatedInput>()
        let mutable input = Unchecked.defaultof<AuthenticatedInput>

        while inbox.channel.Reader.TryRead(&input) do
            pending.Add input

        List.ofSeq pending

    let runAndDrain inbox onUnadmitted run =
        task {
            try
                return! run ()
            finally
                closeAndDrainInbox inbox |> List.iter onUnadmitted
        }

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
