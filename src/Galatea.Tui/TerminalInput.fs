namespace Galatea.Tui

open System
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks
open System.Threading.Channels
open Hex1b
open Hex1b.Input

/// Hex1b 0.168.0 drops the legacy Ctrl+_ byte (US, 0x1f) before key bindings.
/// This adapter uses a reserved xterm key chord that Hex1b does recognize.
module TerminalInput =
    let reservedChord = "Ctrl+Alt+Shift+F12"

    let mapChord chord =
        match chord with
        | "Ctrl+_" -> reservedChord
        // Legacy terminals send these control characters as the same bytes as
        // their named keys. Bind and validate the key Hex1b actually receives.
        | "Ctrl+I"
        | "Ctrl+i" -> "Tab"
        | "Ctrl+J"
        | "Ctrl+j"
        | "Ctrl+M"
        | "Ctrl+m" -> "Enter"
        | "Ctrl+H"
        | "Ctrl+h" -> "Backspace"
        | _ -> chord

    let private pasteStart = [| 0x1buy; 0x5buy; 0x32uy; 0x30uy; 0x30uy; 0x7euy |]
    let private pasteEnd = [| 0x1buy; 0x5buy; 0x32uy; 0x30uy; 0x31uy; 0x7euy |]

    let private syntheticKey =
        [| 0x1buy; 0x5buy; 0x32uy; 0x34uy; 0x3buy; 0x38uy; 0x7euy |]

    /// Only the two bracketed-paste markers are tracked. Every other byte is
    /// forwarded unchanged, including escape sequences split across reads.
    type private LegacyControlUnderscorePresentation(inner: IHex1bTerminalPresentationAdapter) =
        let resized = DelegateEvent<Action<int, int>>()
        let disconnected = DelegateEvent<Action>()
        let mutable startPosition = 0
        let mutable endPosition = 0
        let mutable inPaste = false

        do
            inner.add_Resized (Action<int, int>(fun width height -> resized.Trigger [| box width; box height |]))
            inner.add_Disconnected (Action(fun () -> disconnected.Trigger [||]))

        let advance (marker: byte array) position value =
            if value = marker[position] then position + 1
            elif value = marker[0] then 1
            else 0

        let translate (input: ReadOnlyMemory<byte>) =
            if input.IsEmpty then
                input
            else
                let bytes = input.ToArray()
                let output = ResizeArray<byte>(bytes.Length)

                for value in bytes do
                    if inPaste then
                        endPosition <- advance pasteEnd endPosition value

                        if endPosition = pasteEnd.Length then
                            inPaste <- false
                            endPosition <- 0
                    else
                        startPosition <- advance pasteStart startPosition value

                        if startPosition = pasteStart.Length then
                            inPaste <- true
                            startPosition <- 0

                    if value = 0x1fuy && not inPaste then
                        output.AddRange syntheticKey
                    else
                        output.Add value

                ReadOnlyMemory<byte>(output.ToArray())

        interface IHex1bTerminalPresentationAdapter with
            member _.WriteOutputAsync(data, ct) = inner.WriteOutputAsync(data, ct)

            member _.ReadInputAsync(ct: CancellationToken) =
                ValueTask<ReadOnlyMemory<byte>>(
                    task {
                        let! input = inner.ReadInputAsync ct
                        return translate input
                    }
                )

            member _.Width = inner.Width
            member _.Height = inner.Height
            member _.Capabilities = inner.Capabilities

            [<CLIEvent>]
            member _.Resized = resized.Publish

            [<CLIEvent>]
            member _.Disconnected = disconnected.Publish

            member _.InvalidatePresentation() = inner.InvalidatePresentation()
            member _.AnswersProtocolQueriesDirectly = inner.AnswersProtocolQueriesDirectly
            member _.FlushAsync(ct) = inner.FlushAsync ct
            member _.EnterRawModeAsync(ct) = inner.EnterRawModeAsync ct
            member _.ExitRawModeAsync(ct) = inner.ExitRawModeAsync ct
            member _.GetCursorPosition() = inner.GetCursorPosition()
            member _.DisposeAsync() = inner.DisposeAsync()

    let wrapPresentation (inner: IHex1bTerminalPresentationAdapter) : IHex1bTerminalPresentationAdapter =
        if isNull (box inner) then
            nullArg (nameof inner)

        LegacyControlUnderscorePresentation(inner) :> IHex1bTerminalPresentationAdapter

    /// Hex1b 0.168.0 focuses the hit widget before dispatching a wheel event.
    /// Let that dispatch use its normal target, then restore keyboard focus
    /// before the next input or render, including coalesced wheel + key input.
    let preserveWheelFocus (inner: IHex1bAppTerminalWorkloadAdapter) (getApp: unit -> Hex1bApp option) =
        let mutable saved: (Hex1bApp * Hex1bNode) option = None

        let complete () =
            let previous = saved
            saved <- None

            previous
            |> Option.iter (fun (app, node) ->
                app.FocusWhere(Func<Hex1bNode, bool>(fun candidate -> obj.ReferenceEquals(candidate, node)))
                |> ignore)

        let events =
            { new ChannelReader<Hex1bEvent>() with
                override _.Completion = inner.InputEvents.Completion
                override _.WaitToReadAsync(ct) = inner.InputEvents.WaitToReadAsync ct

                override _.TryRead(value) =
                    complete ()
                    let read = inner.InputEvents.TryRead(&value)

                    if read then
                        match value with
                        | :? Hex1bMouseEvent as mouse when
                            mouse.Button = MouseButton.ScrollUp || mouse.Button = MouseButton.ScrollDown
                            ->
                            saved <-
                                getApp ()
                                |> Option.bind (fun app ->
                                    app.FocusedNode |> Option.ofObj |> Option.map (fun node -> app, node))
                        | _ -> ()

                    read }

        let disconnected = DelegateEvent<Action>()
        inner.add_Disconnected (Action(fun () -> disconnected.Trigger [||]))

        let adapter =
            { new IHex1bAppTerminalWorkloadAdapter with
                member _.InputEvents = events
                member _.Write(text: string) = inner.Write text
                member _.Write(data: ReadOnlySpan<byte>) = inner.Write data
                member _.Flush() = inner.Flush()
                member _.Width = inner.Width
                member _.Height = inner.Height
                member _.Capabilities = inner.Capabilities
                member _.EnterTuiMode() = inner.EnterTuiMode()
                member _.ExitTuiMode() = inner.ExitTuiMode()
                member _.Clear() = inner.Clear()
                member _.SetCursorPosition(left, top) = inner.SetCursorPosition(left, top)
                member _.OutputQueueDepth = inner.OutputQueueDepth
                member _.ReadOutputAsync(ct) = inner.ReadOutputAsync ct
                member _.WriteInputAsync(data, ct) = inner.WriteInputAsync(data, ct)
                member _.ResizeAsync(width, height, ct) = inner.ResizeAsync(width, height, ct)
                member _.DisposeAsync() = inner.DisposeAsync()

                [<CLIEvent>]
                member _.Disconnected = disconnected.Publish }

        adapter, complete
