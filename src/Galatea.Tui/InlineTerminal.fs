namespace Galatea.Tui

open System
open System.Threading.Channels
open System.Text
open System.Text.RegularExpressions
open System.Threading
open System.Threading.Tasks
open Hex1b

/// Keeps one Hex1b app alive while its text frames occupy the bottom of the
/// normal buffer. Only terminal coordinates and committed output are adapted;
/// Hex1b still owns input decoding, editing, layout, and widget rendering.
type internal InlineTerminal(inner: Hex1bAppWorkloadAdapter) =
    let gate = obj ()
    let pending = Channel.CreateBounded<string>(64)
    let terminalHeight () = max 1 inner.Height
    let liveHeight () = min 13 (terminalHeight ())
    let mutable active = false

    let home () =
        sprintf "\u001b[%d;1H" (max 1 (terminalHeight () - liveHeight () + 1))

    let clear () = inner.Write(home () + "\u001b[J")
    let cup = Regex("\u001b\\[(\\d+);(\\d+)H", RegexOptions.CultureInvariant)

    let flushBlocks () =
        let mutable block = ""

        if pending.Reader.TryRead(&block) then
            clear ()
            inner.Write(block.Replace("\r", "").Replace("\n", "\r\n") + "\r\n")

            while pending.Reader.TryRead(&block) do
                inner.Write(block.Replace("\r", "").Replace("\n", "\r\n") + "\r\n")
            // Reserve the live rows using real newlines. The terminal moves the
            // previous blocks into normal scrollback and handles Unicode wrapping.
            inner.Write(String.replicate (liveHeight () - 1) "\r\n")

    let write (value: string) =
        lock gate (fun () ->
            // Full soft-wrap frames start at (1,1); prepend pending blocks once,
            // then rebase the framework's local cursor positions into our region.
            if value.Contains("\u001b[1;1H", StringComparison.Ordinal) then
                flushBlocks ()

            let shifted =
                cup.Replace(
                    value,
                    MatchEvaluator(fun matched ->
                        let row = Int32.Parse matched.Groups[1].Value
                        sprintf "\u001b[%d;%sH" (terminalHeight () - liveHeight () + row) matched.Groups[2].Value)
                )

            inner.Write(shifted.Replace("\u001b[2J", home () + "\u001b[J")))

    member _.Print(text: string, cancellation) =
        let bounded =
            if text.Length <= 32768 then
                text
            else
                text[..32767] + "\n[Preview truncated; use /inspect for saved content.]"

        pending.Writer.WriteAsync(bounded, cancellation)

    interface IHex1bAppTerminalWorkloadAdapter with
        member _.Width = inner.Width
        member _.Height = liveHeight ()
        member _.Capabilities = inner.Capabilities
        member _.OutputQueueDepth = inner.OutputQueueDepth
        member _.InputEvents = inner.InputEvents
        member _.Write(value: string) = write value
        member _.Write(value: ReadOnlySpan<byte>) = write (Encoding.UTF8.GetString value)

        member _.Write(value: ReadOnlyMemory<byte>) =
            write (Encoding.UTF8.GetString value.Span)

        member _.Flush() = inner.Flush()
        member _.Clear() = lock gate clear

        member _.SetCursorPosition(left, top) =
            write (sprintf "\u001b[%d;%dH" (top + 1) (left + 1))

        member _.EnterTuiMode() =
            lock gate (fun () ->
                if not active then
                    active <- true
                    inner.Write("\u001b[?25l\u001b[?2004h" + String.replicate (liveHeight ()) "\r\n" + home ()))

        member _.ExitTuiMode() =
            lock gate (fun () ->
                if active then
                    flushBlocks ()
                    clear ()
                    inner.Write "\u001b[?2004l\u001b[0m\u001b[?25h"
                    active <- false)

        member _.ReadOutputAsync cancellation = inner.ReadOutputAsync cancellation

        member _.WriteInputAsync(data, cancellation) =
            inner.WriteInputAsync(data, cancellation)

        member _.ResizeAsync(width, height, cancellation) =
            lock gate (fun () -> inner.ResizeAsync(max 1 width, max 1 height, cancellation))

        member _.add_Disconnected handler = inner.add_Disconnected handler
        member _.remove_Disconnected handler = inner.remove_Disconnected handler
        member _.DisposeAsync() = inner.DisposeAsync()

    interface IDisposable with
        member _.Dispose() = inner.Dispose()
