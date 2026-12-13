namespace Galatea.Terminal

open System
open System.Threading
open System.Threading.Channels

/// A terminal in memory for tests: input is pushed as text, output is applied
/// to a `VirtualTerminal`, and capability queries receive configured answers.
type TestTerminalDevice
    (
        width: int,
        height: int,
        ?background: byte * byte * byte,
        ?foreground: byte * byte * byte,
        ?keyboard: bool,
        ?synchronized: bool,
        ?colorUpdates: bool,
        ?colorUpdateSetting: int,
        ?modeReports: bool,
        ?sixel: bool,
        ?kitty: bool,
        ?cellPixels: int * int,
        ?beforeWrite: string -> CancellationToken -> unit,
        ?afterWrite: string -> CancellationToken -> unit
    ) =
    let screen = VirtualTerminal(width, height)
    let gate = Lock()
    let input = Channel.CreateUnbounded<byte array>()
    let resized = Event<unit>()
    let log = System.Text.StringBuilder()
    let mutable answered = 0
    let mutable size = struct (width, height)
    let mutable needsRepaint = false
    let mutable lastWriteRepainted = false
    let mutable started = 0
    let mutable unread = [||]
    let mutable unreadOffset = 0
    let mutable reportedBackground = background
    let mutable reportedForeground = foreground

    let reply () =
        let queries = screen.Queries

        for query in queries |> List.skip answered do
            let answer =
                match query with
                | "OSC 11" ->
                    reportedBackground
                    |> Option.map (fun (r, g, b) ->
                        sprintf "\u001b]11;rgb:%02x%02x/%02x%02x/%02x%02x\u001b\\" r r g g b b)
                | "OSC 10" ->
                    reportedForeground
                    |> Option.map (fun (r, g, b) ->
                        sprintf "\u001b]10;rgb:%02x%02x/%02x%02x/%02x%02x\u001b\\" r r g g b b)
                | "keyboard flags" when defaultArg keyboard false -> Some "\u001b[?0u"
                | "DECRQM 2026" ->
                    Some(
                        if defaultArg synchronized true then
                            if screen.ModeEnabled 2026 then
                                "\u001b[?2026;1$y"
                            else
                                "\u001b[?2026;2$y"
                        else
                            "\u001b[?2026;0$y"
                    )
                | "DECRQM 2031" ->
                    let setting =
                        defaultArg colorUpdateSetting (if defaultArg colorUpdates false then 2 else 0)

                    Some(sprintf "\u001b[?2031;%d$y" setting)
                | query when
                    defaultArg modeReports true
                    && query.StartsWith("DECRQM ", StringComparison.Ordinal)
                    ->
                    let mode =
                        Int32.Parse(query.Substring 7, Globalization.CultureInfo.InvariantCulture)

                    let setting = if screen.ModeEnabled mode then 1 else 2
                    Some(sprintf "\u001b[?%d;%d$y" mode setting)
                | "kitty graphics" when defaultArg kitty false -> Some "\u001b_Gi=31;OK\u001b\\"
                | "cell pixel size" -> cellPixels |> Option.map (fun (cw, ch) -> sprintf "\u001b[6;%d;%dt" ch cw)
                | "device attributes" ->
                    Some(
                        if defaultArg sixel false then
                            "\u001b[?62;4;22c"
                        else
                            "\u001b[?62;22c"
                    )
                | _ -> None

            answer
            |> Option.iter (fun text -> input.Writer.TryWrite(Text.Encoding.UTF8.GetBytes text) |> ignore)

        answered <- queries.Length

    member _.Push(text: string) =
        input.Writer.TryWrite(Text.Encoding.UTF8.GetBytes text) |> ignore

    member _.PushBytes(bytes: byte array) = input.Writer.TryWrite bytes |> ignore

    member _.SetColors(background: byte * byte * byte, foreground: byte * byte * byte) =
        Galatea.Sync.withLock gate (fun () ->
            reportedBackground <- Some background
            reportedForeground <- Some foreground)

    member _.Resize(columns: int, rows: int) =
        Galatea.Sync.withLock gate (fun () ->
            lastWriteRepainted <- false
            needsRepaint <- true
            size <- struct (columns, rows)
            screen.Resize(columns, rows))

        resized.Trigger()

    /// End input, as closing the terminal does.
    member _.Close() = input.Writer.TryComplete() |> ignore

    /// Read the screen under the device lock.
    member _.Read(reader: VirtualTerminal -> 'T) =
        Galatea.Sync.withLock gate (fun () -> reader screen)

    member _.ReadFrame(timing: UiFrameTiming, bounds: Rect, read: VirtualTerminal -> 'T) =
        Galatea.Sync.withLock gate (fun () ->
            // A resize can discard cells while an earlier diff is in flight. Wait for a full repaint.
            if
                screen.Width = bounds.Width
                && screen.Height = bounds.Height
                && (not needsRepaint || (timing.OutputCharacters > 0 && lastWriteRepainted))
            then
                needsRepaint <- false
                Some(read screen)
            else
                None)

    member this.Text = this.Read _.Text

    member this.Contains(text: string) =
        this.Read(fun screen -> screen.Contains text)

    member this.Cell(column, row) =
        this.Read(fun screen -> screen[column, row])

    /// Every byte of output written so far.
    member _.Output = Galatea.Sync.withLock gate (fun () -> log.ToString())

    /// How many times the terminal was put in raw mode.
    member _.Starts = started

    /// Environment variables the test terminal reports; by default a
    /// 24-bit color xterm outside a multiplexer.
    member val Environment: Map<string, string> =
        Map [ "TERM", "xterm-256color"; "COLORTERM", "truecolor" ] with get, set

    interface ITerminalEnvironment with
        member this.Variable name = this.Environment.TryFind name

    interface ITerminalDevice with
        member _.Size = Galatea.Sync.withLock gate (fun () -> size)

        member _.Start() =
            Interlocked.Increment(&started) |> ignore

        member _.Stop() = ()

        member _.Read(cancellation) =
            task {
                if unreadOffset = unread.Length then
                    let! more = input.Reader.WaitToReadAsync(cancellation)

                    if more then
                        let! next = input.Reader.ReadAsync(cancellation)
                        unread <- next
                        unreadOffset <- 0

                let count = min 8192 (unread.Length - unreadOffset)
                let chunk = Array.sub unread unreadOffset count
                unreadOffset <- unreadOffset + count
                return chunk
            }

        member _.Write(text: string, cancellation) =
            cancellation.ThrowIfCancellationRequested()
            beforeWrite |> Option.iter (fun callback -> callback text cancellation)

            Galatea.Sync.withLock gate (fun () ->
                log.Append text |> ignore
                lastWriteRepainted <- text.Contains("\u001b[0m\u001b[2J", StringComparison.Ordinal)
                screen.Apply text
                reply ())

            afterWrite |> Option.iter (fun callback -> callback text cancellation)

        [<CLIEvent>]
        member _.Resized = resized.Publish
