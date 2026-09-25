module Galatea.App.TerminalInputTests

open System
open System.Collections.Generic
open System.Text
open System.Threading
open System.Threading.Tasks
open Expecto
open Hex1b
open Hex1b.Tokens
open Galatea.Tui

type private InputPresentation(chunks: byte array list) =
    let pending = Queue<byte array>(chunks)
    let resized = DelegateEvent<Action<int, int>>()
    let disconnected = DelegateEvent<Action>()
    let mutable disposed = false
    let mutable invalidated = false

    member _.WasDisposed = disposed
    member _.WasInvalidated = invalidated
    member _.RaiseResize() = resized.Trigger [| box 90; box 30 |]
    member _.RaiseDisconnect() = disconnected.Trigger [||]

    interface IHex1bTerminalPresentationAdapter with
        member _.WriteOutputAsync(_, _) = ValueTask()

        member _.ReadInputAsync(_) =
            let bytes = if pending.Count = 0 then Array.empty else pending.Dequeue()
            ValueTask<ReadOnlyMemory<byte>>(ReadOnlyMemory<byte>(bytes))

        member _.Width = 80
        member _.Height = 24
        member _.Capabilities = TerminalCapabilities()

        [<CLIEvent>]
        member _.Resized = resized.Publish

        [<CLIEvent>]
        member _.Disconnected = disconnected.Publish

        member _.AnswersProtocolQueriesDirectly = true
        member _.InvalidatePresentation() = invalidated <- true
        member _.FlushAsync(_) = ValueTask()
        member _.EnterRawModeAsync(_) = ValueTask()
        member _.ExitRawModeAsync(_) = ValueTask()
        member _.GetCursorPosition() = 4, 7

        member _.DisposeAsync() =
            disposed <- true
            ValueTask()

let private read (presentation: IHex1bTerminalPresentationAdapter) =
    presentation.ReadInputAsync CancellationToken.None
    |> fun task -> task.AsTask().GetAwaiter().GetResult().ToArray()

let tests =
    testList
        "terminal input"
        [ testCase "ordinary Ctrl+_ becomes a recognized reserved key"
          <| fun () ->
              let source = InputPresentation([ [| 0x1fuy |] ])
              let adapted = TerminalInput.wrapPresentation source
              let bytes = read adapted
              Expect.equal (Encoding.ASCII.GetString bytes) "\u001b[24;8~" "xterm F12 with all modifiers"

              Expect.equal
                  (TerminalInput.mapChord "Ctrl+_")
                  TerminalInput.reservedChord
                  "binding uses transformed chord"

              Expect.equal (TerminalInput.mapChord "Ctrl+A") "Ctrl+A" "other shortcuts unchanged"
              Expect.equal (TerminalInput.mapChord "Ctrl+I") "Tab" "legacy Ctrl+I is Tab"
              Expect.equal (TerminalInput.mapChord "Ctrl+M") "Enter" "legacy Ctrl+M is Enter"
              Expect.equal (TerminalInput.mapChord "Ctrl+i") "Tab" "lowercase Ctrl+i is Tab"
              Expect.equal (TerminalInput.mapChord "Ctrl+m") "Enter" "lowercase Ctrl+m is Enter"
              Expect.equal (TerminalInput.mapChord "Ctrl+J") "Enter" "legacy Ctrl+J is Enter"
              Expect.equal (TerminalInput.mapChord "Ctrl+j") "Enter" "lowercase Ctrl+j is Enter"
              Expect.equal (TerminalInput.mapChord "Ctrl+H") "Backspace" "legacy Ctrl+H is Backspace"
              Expect.equal (TerminalInput.mapChord "Ctrl+h") "Backspace" "lowercase Ctrl+h is Backspace"

              match AnsiTokenizer.Tokenize(Encoding.ASCII.GetString bytes) |> Seq.toList with
              | [ :? SpecialKeyToken as key ] ->
                  Expect.equal key.KeyCode 24 "F12 token"
                  Expect.equal key.Modifiers 8 "Ctrl, Alt and Shift token"
              | tokens -> failtestf "Expected one special-key token; got %A" tokens
          testCase "split paste markers preserve pasted Ctrl+_ and later key"
          <| fun () ->
              let source =
                  InputPresentation(
                      [ Encoding.ASCII.GetBytes "before\u001b[20"
                        [| 0x30uy; 0x7euy; 0x1fuy |]
                        Encoding.ASCII.GetBytes "paste\u001b[201"
                        [| 0x7euy; 0x1fuy |] ]
                  )

              let adapted = TerminalInput.wrapPresentation source

              let output =
                  [ for _ in 1..4 do
                        yield! read adapted ]
                  |> List.toArray

              let expected =
                  Array.concat
                      [ Encoding.ASCII.GetBytes "before\u001b[200~"
                        [| 0x1fuy |]
                        Encoding.ASCII.GetBytes "paste\u001b[201~\u001b[24;8~" ]

              Expect.equal output expected "paste bytes and marker boundaries survive"
          testCase "adapter preserves presentation behavior and ownership"
          <| fun () ->
              let source = InputPresentation([])
              let adapted = TerminalInput.wrapPresentation source
              let mutable resize = None
              let mutable disconnected = false
              adapted.add_Resized (Action<int, int>(fun width height -> resize <- Some(width, height)))
              adapted.add_Disconnected (Action(fun () -> disconnected <- true))
              source.RaiseResize()
              source.RaiseDisconnect()
              adapted.InvalidatePresentation()
              Expect.equal resize (Some(90, 30)) "resize forwarded"
              Expect.isTrue disconnected "disconnect forwarded"
              Expect.isTrue source.WasInvalidated "invalidation delegated"
              Expect.isTrue adapted.AnswersProtocolQueriesDirectly "query ownership forwarded"
              Expect.equal (adapted.GetCursorPosition()) (4, 7) "cursor position delegated"
              adapted.DisposeAsync().AsTask().GetAwaiter().GetResult()
              Expect.isTrue source.WasDisposed "inner adapter disposed" ]
