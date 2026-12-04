namespace Galatea.Terminal

open System
open System.Collections.Generic
open System.Diagnostics
open System.Text
open System.Threading
open System.Threading.Tasks

/// The byte stream and window of one terminal. Implementations put input in
/// raw mode on `Start` and restore it on `Stop`.
type ITerminalDevice =
    /// The window size in columns and rows.
    abstract Size: struct (int * int)
    abstract Start: unit -> unit
    abstract Stop: unit -> unit
    /// Read at most 8192 bytes; an empty array means input has ended.
    abstract Read: CancellationToken -> Task<byte array>
    /// Write all bytes or fail. Cancellation must interrupt transport backpressure.
    /// Calls are serialized; Stop runs only after the last write has returned.
    abstract Write: text: string * cancellation: CancellationToken -> unit

    [<CLIEvent>]
    abstract Resized: IEvent<unit>

/// Native terminals consume composed UTF-8 output without materializing its raster as text.
type internal ITerminalOutputDevice =
    abstract WriteOutput: TerminalOutput * CancellationToken -> unit

/// A device that describes its own environment, such as a test terminal,
/// instead of the process environment variables.
type ITerminalEnvironment =
    abstract Variable: name: string -> string option

/// What the terminal reported about itself at startup.
type TerminalCapabilities =
    {
        Background: (byte * byte * byte) option
        Foreground: (byte * byte * byte) option
        /// Enhanced keyboard flags the terminal supports, when it answered.
        KeyboardFlags: int option
        /// DECRQM setting for color palette update notifications (mode 2031).
        ColorUpdateMode: ModeSetting option
        SynchronizedOutput: bool
        RemoteSession: bool
        Multiplexed: bool
        KittyGraphics: bool
        Sixel: bool
        CellPixels: (int * int) option
        Name: string
        Output: OutputOptions
    }

    static member Unknown =
        {
            Background = None
            Foreground = None
            KeyboardFlags = None
            ColorUpdateMode = None
            SynchronizedOutput = false
            RemoteSession = false
            Multiplexed = false
            KittyGraphics = false
            Sixel = false
            CellPixels = None
            Name = ""
            Output = OutputOptions.Conservative
        }

[<RequireQualifiedAccess>]
type NotificationProtocol =
    | Osc9
    | Osc99
    | Bell

module TerminalCapabilities =
    let private isMultiplexed (value: string -> string) (term: string) =
        not (String.IsNullOrWhiteSpace(value "TMUX"))
        || not (String.IsNullOrWhiteSpace(value "STY"))
        || term.StartsWith("screen", StringComparison.Ordinal)
        || term.StartsWith("tmux", StringComparison.Ordinal)

    let internal clipboardControl environment (text: string) =
        let value key =
            environment key |> Option.defaultValue ""

        let term = value "TERM"
        let program = value "TERM_PROGRAM"
        let limit = 74_994
        let bytes = Encoding.UTF8.GetByteCount text

        if
            term.Equals("linux", StringComparison.OrdinalIgnoreCase)
            || term.Equals("dumb", StringComparison.OrdinalIgnoreCase)
        then
            Error $"TERM=%s{term} does not support OSC 52 clipboard writes."
        elif program.Equals("Apple_Terminal", StringComparison.OrdinalIgnoreCase) then
            Error "Apple Terminal does not support OSC 52 clipboard writes."
        elif text.Contains('\000') then
            Error "Text containing NUL cannot be copied reliably."
        elif bytes > limit then
            Error $"OSC 52 copy requires %d{bytes} UTF-8 bytes. The limit is %d{limit} bytes."
        else
            let payload = Convert.ToBase64String(Encoding.UTF8.GetBytes text)
            let prefix = "\u001b]52;c;"
            let raw = prefix + payload + "\u0007"

            if not (String.IsNullOrWhiteSpace(value "TMUX")) then
                Ok(raw + "\u001bPtmux;" + raw.Replace("\u001b", "\u001b\u001b") + "\u001b\\")
            elif not (String.IsNullOrWhiteSpace(value "STY")) then
                let output = StringBuilder("\u001bP" + prefix)

                for offset in 0..76 .. payload.Length - 1 do
                    if offset > 0 then
                        output.Append("\u001b\\\u001bP") |> ignore

                    output.Append(payload, offset, min 76 (payload.Length - offset)) |> ignore

                Ok(output.Append("\u0007\u001b\\").ToString())
            else
                Ok raw

    let notificationProtocol environment (name: string) =
        let value key =
            environment key |> Option.defaultValue ""

        let term = value "TERM"
        let program = value "TERM_PROGRAM"

        let contains (part: string) =
            name.Contains(part, StringComparison.OrdinalIgnoreCase)
            || program.Equals(part, StringComparison.OrdinalIgnoreCase)
            || term.Equals(part, StringComparison.OrdinalIgnoreCase)

        if isMultiplexed value term then
            NotificationProtocol.Bell
        elif
            value "KITTY_WINDOW_ID" <> ""
            || term = "xterm-kitty"
            || List.exists contains [ "kitty"; "foot"; "foot-extra" ]
        then
            NotificationProtocol.Osc99
        elif
            term = "xterm-ghostty"
            || List.exists contains [ "ghostty"; "iTerm"; "iTerm.app"; "WezTerm" ]
        then
            NotificationProtocol.Osc9
        else
            NotificationProtocol.Bell

    let formatNotification (applicationId: string) protocol (message: string) =
        if protocol = NotificationProtocol.Bell then
            "\u0007"
        else
            let limit = 120
            let output = StringBuilder(limit)
            let mutable index = 0
            let mutable space = false
            let mutable truncated = false

            while index < message.Length && output.Length < limit && not truncated do
                let mutable rune = Rune.ReplacementChar

                if Rune.TryGetRuneAt(message, index, &rune) then
                    let width = rune.Utf16SequenceLength

                    if Rune.IsWhiteSpace rune then
                        space <- output.Length > 0
                    elif not (Rune.IsControl rune) then
                        let separator = if space then 1 else 0

                        if output.Length + separator + width > limit then
                            truncated <- true
                        else
                            if space then
                                output.Append ' ' |> ignore

                            if rune.Value = int ';' then
                                output.Append ':' |> ignore
                            else
                                output.Append(message, index, width) |> ignore

                            space <- false

                    index <- index + width
                else
                    index <- index + 1

            let text = output.ToString()

            match protocol, text with
            | _, ""
            | NotificationProtocol.Bell, _ -> "\u0007"
            | NotificationProtocol.Osc9, _ -> $"\u001b]9;%s{text}\u0007"
            | NotificationProtocol.Osc99, _ -> $"\u001b]99;i=%s{applicationId}:d=1;%s{text}\u001b\\"

    /// Output features from the environment and the terminal's answers.
    let output (environment: string -> string option) (synchronized: bool) (name: string) =
        let value name =
            environment name |> Option.defaultValue ""

        let program = value "TERM_PROGRAM"
        let term = value "TERM"
        let colorTerm = value "COLORTERM"
        let multiplexed = isMultiplexed value term

        let modern =
            [ "ghostty"; "kitty"; "WezTerm"; "iTerm.app"; "vscode" ]
            |> List.exists (fun known -> program.Equals(known, StringComparison.OrdinalIgnoreCase))
            || value "KITTY_WINDOW_ID" <> ""
            || value "WT_SESSION" <> ""
            || [ "ghostty"; "kitty"; "WezTerm"; "foot"; "iTerm" ]
               |> List.exists (fun known -> name.Contains(known, StringComparison.OrdinalIgnoreCase))

        let depth =
            if colorTerm = "truecolor" || colorTerm = "24bit" || modern then
                TrueColor
            elif term = "linux" || term = "dumb" || term = "vt100" then
                Palette16
            else
                Palette256

        {
            ColorDepth = depth
            SynchronizedOutput = synchronized
            Hyperlinks = term <> "linux" && term <> "dumb" && program <> "Apple_Terminal"
            StyledUnderlines = modern && not multiplexed
        }

    let withGraphics (environment: string -> string option) (capabilities: TerminalCapabilities) =
        let value name =
            environment name |> Option.defaultValue ""

        let program = value "TERM_PROGRAM"
        let term = value "TERM"

        let capabilities =
            { capabilities with
                Multiplexed = isMultiplexed value term
                RemoteSession =
                    [ "SSH_TTY"; "SSH_CONNECTION"; "SSH_CLIENT"; "MOSH_IP" ]
                    |> List.exists (fun name -> not (String.IsNullOrWhiteSpace(value name)))
            }

        if capabilities.Multiplexed then
            { capabilities with
                KittyGraphics = false
                Sixel = false
            }
        else
            let inWsl = value "WSL_DISTRO_NAME" <> "" || value "WSL_INTEROP" <> ""

            let kitty =
                capabilities.KittyGraphics
                || value "KITTY_WINDOW_ID" <> ""
                || term.Equals("xterm-kitty", StringComparison.OrdinalIgnoreCase)
                || term.Equals("xterm-ghostty", StringComparison.OrdinalIgnoreCase)
                || (not inWsl
                    && ([ "kitty"; "ghostty"; "WezTerm" ]
                        |> List.exists (fun known -> program.Equals(known, StringComparison.OrdinalIgnoreCase))
                        || [ "kitty"; "ghostty"; "WezTerm" ]
                           |> List.exists (fun known ->
                               capabilities.Name.Contains(known, StringComparison.OrdinalIgnoreCase))))

            let sixel =
                capabilities.Sixel
                || value "WT_SESSION" <> ""
                || [ "WezTerm"; "mintty"; "foot" ]
                   |> List.exists (fun known -> program.Equals(known, StringComparison.OrdinalIgnoreCase))
                || [ "foot"; "WezTerm"; "mintty" ]
                   |> List.exists (fun known -> capabilities.Name.Contains(known, StringComparison.OrdinalIgnoreCase))

            { capabilities with
                KittyGraphics = kitty
                Sixel = sixel
            }

    let internal resolveOutput environment (capabilities: TerminalCapabilities) =
        let options = output environment capabilities.SynchronizedOutput capabilities.Name
        withGraphics environment { capabilities with Output = options }

    let internal environment (device: ITerminalDevice) environment =
        match environment, box device with
        | Some lookup, _ -> lookup
        | None, (:? ITerminalEnvironment as described) -> described.Variable
        | None, _ -> fun (name: string) -> Environment.GetEnvironmentVariable name |> Option.ofObj

    let private colorQueries = "\u001b]11;?\u001b\\\u001b]10;?\u001b\\"
    let private cellPixelQuery = "\u001b[16t"
    let internal enableColorUpdates = "\u001b[?2031h"
    let internal pushKeyboard = "\u001b[>5u"

    let internal refreshQueries colors cellPixels enableUpdates =
        (if enableUpdates then enableColorUpdates else "")
        + (if colors then colorQueries else "")
        + (if cellPixels then cellPixelQuery else "")

    // Probe before changing any mode. Unknown modes also use xterm's private
    // save/restore extension; on terminals supporting neither, cleanup uses
    // conventional shell defaults because the original state is unknowable.
    let private ownedModes = [ 1049; 25; 1000; 1002; 1003; 1006; 2004; 1004; 2026 ]

    let private setMode mode enabled =
        $"\u001b[?{mode}{(if enabled then 'h' else 'l')}"

    let internal saveModes =
        ownedModes |> List.map (fun mode -> $"\u001b[?{mode}s") |> String.concat ""

    let internal enterModes (originalModes: Dictionary<int, ModeSetting>) =
        ownedModes
        |> List.filter (fun mode -> mode <> 2026)
        |> List.choose (fun mode ->
            let enabled = mode <> 25

            match originalModes.TryGetValue mode with
            | true, ModeSetting.PermanentlyEnabled
            | true, ModeSetting.PermanentlyDisabled -> None
            | true, setting when (setting = ModeSetting.Enabled) = enabled -> None
            | _ -> Some(setMode mode enabled))
        |> String.concat ""

    let internal leaveModes (originalModes: Dictionary<int, ModeSetting>) colorUpdates keyboard managedCursorColor =
        let restore mode =
            match originalModes.TryGetValue mode with
            | true, ModeSetting.Enabled -> setMode mode true
            | true, ModeSetting.Disabled -> setMode mode false
            | true, ModeSetting.PermanentlyEnabled
            | true, ModeSetting.PermanentlyDisabled -> ""
            | _ -> setMode mode (mode = 25) + $"\u001b[?{mode}r"

        "\u0018\u001b\\\u001b[?2026l"
        + (if colorUpdates then "\u001b[?2031l" else "")
        + (if keyboard then "\u001b[<u" else "")
        + "\u001b[0m"
        + (List.rev ownedModes |> List.map restore |> String.concat "")
        + (if managedCursorColor then "\u001b]112\u001b\\" else "")

    let private probeQueries =
        "\u001b[?u"
        + colorQueries
        + "\u001b[?2031$p"
        + (ownedModes |> List.map (fun mode -> $"\u001b[?{mode}$p") |> String.concat "")
        + "\u001b_Gi=31,s=1,v=1,a=q,t=d,f=24;AAAA\u001b\\"
        + cellPixelQuery
        + "\u001b[>0q\u001b[c"

    /// Enhanced keyboard reporting is skipped where it is known to misbehave:
    /// VS Code under WSL breaks dead keys with it.
    let internal keyboardAllowed environment =
        let value name =
            environment name |> Option.defaultValue ""

        not (value "TERM_PROGRAM" = "vscode" && value "WSL_DISTRO_NAME" <> "")

    let internal applyReply (current: TerminalCapabilities) reply =
        match reply with
        | DeviceAttributes parameters ->
            let parts = parameters.Split(';')

            if parts.Length > 1 && Array.contains "4" parts[1..] then
                { current with Sixel = true }
            else
                current
        | ColorReport(TerminalColor.Background, r, g, b) ->
            { current with
                Background = Some(r, g, b)
            }
        | ColorReport(TerminalColor.Foreground, r, g, b) ->
            { current with
                Foreground = Some(r, g, b)
            }
        | KeyboardFlags flags ->
            { current with
                KeyboardFlags = Some flags
            }
        | ModeReport(2031, setting) ->
            { current with
                ColorUpdateMode = Some setting
            }
        | ModeReport(2026, setting) ->
            { current with
                SynchronizedOutput = setting = ModeSetting.Enabled || setting = ModeSetting.Disabled
            }
        | TerminalName name -> { current with Name = name }
        | CellPixelSize(width, height) ->
            { current with
                CellPixels = Some(width, height)
            }
        | KittyGraphicsSupported -> { current with KittyGraphics = true }
        | _ -> current

    let internal probe
        (inbox: UiMailbox)
        (buffered: Queue<UiDelivery>)
        (writer: TerminalWriter)
        (originalModes: Dictionary<int, ModeSetting>)
        (cancellation: CancellationToken)
        =
        task {
            let mutable finishRequested = false

            let! _ = writer.WriteTextAsync(probeQueries, cancellation)
            let mutable found = TerminalCapabilities.Unknown
            let deadline = Stopwatch.GetTimestamp()
            let mutable answered = false
            let mutable sawDeviceAttributes = false

            while not answered && Stopwatch.GetElapsedTime(deadline).TotalMilliseconds < 300. do
                let remaining = 300. - Stopwatch.GetElapsedTime(deadline).TotalMilliseconds

                use timeout =
                    new CancellationTokenSource(TimeSpan.FromMilliseconds(max 1. remaining))

                use linked =
                    CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellation)

                try
                    match inbox.TryTake() with
                    | Some delivery ->
                        match delivery.Message with
                        | Input events ->
                            let deferred = ResizeArray<InputEvent>()
                            let mutable retained = false

                            try
                                for event in events do
                                    match event with
                                    | Reply(DeviceAttributes _ as reply) ->
                                        sawDeviceAttributes <- true
                                        found <- applyReply found reply
                                    | Reply(ModeReport(mode, setting) as reply) ->
                                        if List.contains mode ownedModes then
                                            originalModes[mode] <- setting

                                        found <- applyReply found reply
                                    | Reply reply -> found <- applyReply found reply
                                    | other -> deferred.Add other

                                if deferred.Count > 0 then
                                    buffered.Enqueue(
                                        new UiDelivery(
                                            Input(List.ofSeq deferred),
                                            fun () -> (delivery :> IDisposable).Dispose()
                                        )
                                    )

                                    retained <- true
                            finally
                                if not retained then
                                    (delivery :> IDisposable).Dispose()

                            answered <-
                                sawDeviceAttributes
                                && found.ColorUpdateMode.IsSome
                                && originalModes.Count = ownedModes.Length
                        | Finish ->
                            (delivery :> IDisposable).Dispose()
                            finishRequested <- true
                            answered <- true
                        | Run _ -> buffered.Enqueue delivery
                    | None ->
                        inbox.TakeSignals() |> ignore
                        do! inbox.WaitAsync linked.Token
                with :? OperationCanceledException ->
                    answered <- true

            return found, finishRequested
        }
