namespace Galatea.Terminal

open System
open System.Collections.Generic
open System.Globalization
open System.Runtime.InteropServices
open System.Text

type MouseButton =
    | NoButton
    | Left
    | Middle
    | Right
    | WheelUp
    | WheelDown
    | WheelLeft
    | WheelRight

type MouseAction =
    | Press
    | Release
    /// Pointer movement with a button held.
    | Drag
    /// Pointer movement without a button.
    | Move

/// A pointer event at a zero-based column and row.
type MouseEvent =
    {
        Button: MouseButton
        Action: MouseAction
        Column: int
        Row: int
        Modifiers: Modifiers
    }

[<RequireQualifiedAccess>]
type TerminalColor =
    | Foreground
    | Background
    | Palette of index: int

[<RequireQualifiedAccess>]
type ModeSetting =
    | Unsupported
    | Enabled
    | Disabled
    | PermanentlyEnabled
    | PermanentlyDisabled
    | Unrecognized of int

/// An answer to a capability query the client sent.
type TerminalReply =
    /// Primary device attributes, which every terminal answers; it marks the
    /// end of a batch of queries.
    | DeviceAttributes of string
    /// The terminal's current enhanced keyboard flags.
    | KeyboardFlags of int
    /// OSC 10 foreground, OSC 11 background, or an OSC 4 palette entry.
    | ColorReport of color: TerminalColor * red: byte * green: byte * blue: byte
    | ModeReport of mode: int * setting: ModeSetting
    /// A DEC mode 2031 notification: 1 is dark, 2 is light.
    | ColorSchemeChanged of preference: int
    /// XTVERSION: the terminal's name and version.
    | TerminalName of string
    /// XTWINOPS 16t: logical pixel width and height of one character cell.
    | CellPixelSize of width: int * height: int
    /// Kitty graphics query (`a=q,i=31`) acknowledged by the terminal.
    | KittyGraphicsSupported

type InputEvent =
    | KeyInput of KeyPress
    /// Printable text typed without Ctrl or Alt, possibly several characters.
    | TextInput of string
    /// Bracketed paste content, never interpreted as keys.
    | Paste of string
    | MouseInput of MouseEvent
    | FocusChange of focused: bool
    | Reply of TerminalReply

/// Decodes terminal input bytes into events. Input may arrive in arbitrary
/// chunks: an incomplete UTF-8 character or escape sequence waits for the next
/// chunk. A lone Escape is ambiguous with the start of a sequence, so the
/// caller calls `Flush` after a short quiet period.
type InputDecoder() =
    let pending = List<byte>()
    let paste = List<byte>()
    // Bytes that may begin the paste end marker, held until it matches or not.
    let held = List<byte>()
    let mutable discardingCsi = false
    let mutable pasting = false
    let mutable pasteOverflow = false
    let maximumPasteBytes = 16 * 1024 * 1024
    let pasteEnd = [| 0x1buy; byte '['; byte '2'; byte '0'; byte '1'; byte '~' |]

    static let modifierBits value =
        let bits = max 0 (value - 1)

        (if bits &&& 1 <> 0 then Modifiers.Shift else Modifiers.None)
        ||| (if bits &&& 2 <> 0 then Modifiers.Alt else Modifiers.None)
        ||| (if bits &&& 4 <> 0 then Modifiers.Ctrl else Modifiers.None)
        ||| (if bits &&& 8 <> 0 then Modifiers.Super else Modifiers.None)

    static let parseNumber (text: string) =
        match Int32.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture) with
        | true, value -> Some value
        | _ -> None

    static let key key (modifiers: Modifiers) =
        let resolved =
            match key with
            | Key.Character "√" when modifiers.HasFlag Modifiers.Alt -> Key.Character "V"
            | Key.Character "π" when modifiers.HasFlag Modifiers.Alt -> Key.Character "P"
            | other -> other

        KeyInput
            {
                Key = resolved
                Modifiers = modifiers
            }

    /// The key for a C0 control byte, as legacy terminals report Ctrl chords.
    static let controlKey (value: byte) modifiers =
        match value with
        | 0x0duy
        | 0x0auy -> key Key.Enter modifiers
        | 0x09uy -> key Key.Tab modifiers
        | 0x08uy
        | 0x7fuy -> key Key.Backspace modifiers
        | 0x1buy -> key Key.Escape modifiers
        | 0x00uy -> key Key.Space (modifiers ||| Modifiers.Ctrl)
        | value when value >= 0x01uy && value <= 0x1auy ->
            key (Key.Character(string<char>(char (int 'A' + int value - 1)))) (modifiers ||| Modifiers.Ctrl)
        | 0x1cuy -> key (Key.Character "\\") (modifiers ||| Modifiers.Ctrl)
        | 0x1duy -> key (Key.Character "]") (modifiers ||| Modifiers.Ctrl)
        | 0x1euy -> key (Key.Character "^") (modifiers ||| Modifiers.Ctrl)
        | _ -> key (Key.Character "_") (modifiers ||| Modifiers.Ctrl)

    /// The key for a Unicode code point reported by an enhanced keyboard protocol.
    static let codepointKey code modifiers =
        match code with
        | 13 -> Some(key Key.Enter modifiers)
        | 9 -> Some(key Key.Tab modifiers)
        | 27 -> Some(key Key.Escape modifiers)
        | 127
        | 8 -> Some(key Key.Backspace modifiers)
        | 32 -> Some(key Key.Space modifiers)
        | code when code > 32 && (code < 0xE000 || code > 0xFFFF) && Rune.IsValid code ->
            let text = (Rune code).ToString()

            // Typed text without Ctrl or Alt stays text so editors receive it.
            if modifiers &&& (Modifiers.Ctrl ||| Modifiers.Alt ||| Modifiers.Super) = Modifiers.None then
                let shown =
                    if
                        modifiers.HasFlag Modifiers.Shift
                        && text.Length = 1
                        && Char.IsAsciiLetterLower text[0]
                    then
                        text.ToUpperInvariant()
                    else
                        text

                Some(TextInput shown)
            else
                Some(key (Key.Character(KeyChord.character text)) modifiers)
        | _ -> None

    static let tildeKey number =
        match number with
        | 1
        | 7 -> Some Key.Home
        | 2 -> Some Key.Insert
        | 3 -> Some Key.Delete
        | 4
        | 8 -> Some Key.End
        | 5 -> Some Key.PageUp
        | 6 -> Some Key.PageDown
        | n when n >= 11 && n <= 15 -> Some(Key.Function(n - 10))
        | n when n >= 17 && n <= 21 -> Some(Key.Function(n - 11))
        | n when n >= 23 && n <= 26 -> Some(Key.Function(n - 12))
        | n when n >= 28 && n <= 29 -> Some(Key.Function(n - 13))
        | n when n >= 31 && n <= 34 -> Some(Key.Function(n - 14))
        | _ -> None

    static let letterKey final =
        match final with
        | 'A' -> Some Key.Up
        | 'B' -> Some Key.Down
        | 'C' -> Some Key.Right
        | 'D' -> Some Key.Left
        | 'H' -> Some Key.Home
        | 'F' -> Some Key.End
        | 'P' -> Some(Key.Function 1)
        | 'Q' -> Some(Key.Function 2)
        | 'R' -> Some(Key.Function 3)
        | 'S' -> Some(Key.Function 4)
        | _ -> None

    /// OSC color values look like rgb:RRRR/GGGG/BBBB with 1–4 hex digits each.
    static let parseColor (value: string) =
        if not (value.StartsWith("rgb:", StringComparison.OrdinalIgnoreCase)) then
            None
        else
            let channels = value.Substring(4).Split('/')

            let scale (digits: string) =
                if digits.Length < 1 || digits.Length > 4 then
                    None
                else
                    match Int32.TryParse(digits, NumberStyles.HexNumber, CultureInfo.InvariantCulture) with
                    | true, number ->
                        let maximum = (1 <<< (4 * digits.Length)) - 1
                        Some(byte (Math.Round(float number * 255. / float maximum)))
                    | _ -> None

            match channels |> Array.map scale with
            | [| Some r; Some g; Some b |] -> Some(r, g, b)
            | _ -> None

    static let osc (body: string) =
        let separator = body.IndexOf ';'

        if separator < 0 then
            None
        else
            let command = body.Substring(0, separator)
            let rest = body.Substring(separator + 1)

            match command with
            | "10"
            | "11" ->
                parseColor rest
                |> Option.map (fun (r, g, b) ->
                    Reply(
                        ColorReport(
                            (if command = "10" then
                                 TerminalColor.Foreground
                             else
                                 TerminalColor.Background),
                            r,
                            g,
                            b
                        )
                    ))
            | "4" ->
                let parts = rest.Split(';', 2)

                match parts with
                | [| index; color |] ->
                    match parseNumber index, parseColor color with
                    | Some index, Some(r, g, b) -> Some(Reply(ColorReport(TerminalColor.Palette index, r, g, b)))
                    | _ -> None
                | _ -> None
            | _ -> None

    static let sgrMouse (parameters: string) final =
        match parameters.Split(';') |> Array.map parseNumber with
        | [| Some code; Some column; Some row |] ->
            let modifiers =
                (if code &&& 4 <> 0 then Modifiers.Shift else Modifiers.None)
                ||| (if code &&& 8 <> 0 then Modifiers.Alt else Modifiers.None)
                ||| (if code &&& 16 <> 0 then Modifiers.Ctrl else Modifiers.None)

            let motion = code &&& 32 <> 0
            let wheel = code &&& 64 <> 0

            let button =
                match code &&& 3, wheel with
                | 0, false -> Left
                | 1, false -> Middle
                | 2, false -> Right
                | 3, false -> NoButton
                | 0, true -> WheelUp
                | 1, true -> WheelDown
                | 2, true -> WheelLeft
                | _ -> WheelRight

            let action =
                if wheel then Press
                elif final = 'm' then Release
                elif motion && button = NoButton then Move
                elif motion then Drag
                elif button = NoButton then Release
                else Press

            Some(
                MouseInput
                    {
                        Button = button
                        Action = action
                        Column = column - 1
                        Row = row - 1
                        Modifiers = modifiers
                    }
            )
        | _ -> None

    /// Interpret one complete CSI sequence.
    static let csi (marker: char) (parameters: string) (intermediates: string) (final: char) =
        let numbers () =
            parameters.Split(';')
            |> Array.map (fun part -> part.Split(':')[0] |> parseNumber)

        match marker, intermediates, final with
        | '<', "", ('M' | 'm') -> sgrMouse parameters final
        | '?', "", 'u' -> parseNumber parameters |> Option.map (KeyboardFlags >> Reply)
        | '?', "", 'c' -> Some(Reply(DeviceAttributes parameters))
        | '?', "$", 'y' ->
            match numbers () with
            | [| Some mode; Some setting |] ->
                let setting =
                    match setting with
                    | 0 -> ModeSetting.Unsupported
                    | 1 -> ModeSetting.Enabled
                    | 2 -> ModeSetting.Disabled
                    | 3 -> ModeSetting.PermanentlyEnabled
                    | 4 -> ModeSetting.PermanentlyDisabled
                    | other -> ModeSetting.Unrecognized other

                Some(Reply(ModeReport(mode, setting)))
            | _ -> None
        | '?', "", 'n' ->
            match numbers () with
            | [| Some 997; Some preference |] when preference = 1 || preference = 2 ->
                Some(Reply(ColorSchemeChanged preference))
            | _ -> None
        | '\000', "", 'I' when parameters = "" -> Some(FocusChange true)
        | '\000', "", 'O' when parameters = "" -> Some(FocusChange false)
        | '\000', "", 'Z' -> Some(key Key.Tab Modifiers.Shift)
        | '\000', "", 't' ->
            match numbers () with
            | [| Some 6; Some height; Some width |] when width >= 1 && width <= 128 && height >= 1 && height <= 255 ->
                Some(Reply(CellPixelSize(width, height)))
            | _ -> None
        | '\000', "", 'u' ->
            // Enhanced keyboard: code[:shifted[:base]];modifiers[:event][;text]
            let fields = parameters.Split(';')
            let codes = fields[0].Split(':')
            let unshifted = codes[0] |> parseNumber

            let modifierField =
                if fields.Length > 1 then
                    fields[1].Split(':')
                else
                    [| "1" |]

            let modifiers =
                modifierField[0] |> parseNumber |> Option.defaultValue 1 |> modifierBits

            let release = modifierField.Length > 1 && modifierField[1] = "3"

            let chord =
                modifiers &&& (Modifiers.Ctrl ||| Modifiers.Alt ||| Modifiers.Super)
                <> Modifiers.None

            let code, modifiers =
                match unshifted, Array.tryItem 2 codes |> Option.bind parseNumber with
                | Some primary, Some physical when
                    (primary < 32 || primary > 126)
                    && Rune.IsValid physical
                    && physical >= 32
                    && chord
                    ->
                    Some physical, modifiers
                | _ ->
                    let shifted =
                        if not chord && modifiers.HasFlag Modifiers.Shift then
                            Array.tryItem 1 codes |> Option.bind parseNumber
                        else
                            None

                    match shifted with
                    | Some code when Some code <> unshifted -> Some code, modifiers &&& ~~~Modifiers.Shift
                    | _ -> unshifted, modifiers

            match code with
            | Some code when not release ->
                let reported = codepointKey code modifiers

                // Report text associated with a typed key when the terminal sends it.
                match reported, fields with
                | Some(TextInput _), [| _; _; text |] ->
                    let characters =
                        text.Split(':')
                        |> Array.choose parseNumber
                        |> Array.filter Rune.IsValid
                        |> Array.map (fun value -> (Rune value).ToString())

                    Some(TextInput(String.Concat characters))
                | _ -> reported
            | _ -> None
        | '\000', "", '~' ->
            match numbers () with
            | [| Some 27; Some modifiers; Some code |] -> codepointKey code (modifierBits modifiers)
            | values when values.Length >= 1 ->
                match values[0] |> Option.bind tildeKey with
                | Some found ->
                    let modifiers =
                        if values.Length > 1 then
                            values[1] |> Option.defaultValue 1 |> modifierBits
                        else
                            Modifiers.None

                    Some(key found modifiers)
                | None -> None
            | _ -> None
        | '\000', "", letter ->
            match letterKey letter with
            | Some found ->
                let values = numbers ()

                let modifiers =
                    if values.Length > 1 then
                        values[1] |> Option.defaultValue 1 |> modifierBits
                    else
                        Modifiers.None

                // A cursor-position report also ends in R; only keys carry "1;".
                if letter = 'R' && not (values.Length = 2 && values[0] = Some 1) then
                    None
                else
                    Some(key found modifiers)
            | None -> None
        | _ -> None

    let decodeText (bytes: List<byte>) start count =
        Encoding.UTF8.GetString(CollectionsMarshal.AsSpan(bytes).Slice(start, count))

    /// The length of a complete UTF-8 sequence starting with this lead byte.
    let sequenceLength (lead: byte) =
        if lead < 0x80uy then 1
        elif lead >= 0xF0uy && lead <= 0xF4uy then 4
        elif lead >= 0xE0uy && lead <= 0xEFuy then 3
        elif lead >= 0xC2uy && lead <= 0xDFuy then 2
        else 1

    let keep (value: byte) =
        if paste.Count < maximumPasteBytes then
            paste.Add value
        else
            pasteOverflow <- true

    /// Add one paste byte; returns true when it completes the end marker.
    let pasteByte (value: byte) =
        if value = pasteEnd[held.Count] then
            held.Add value
            held.Count = pasteEnd.Length
        else
            for earlier in held do
                keep earlier

            held.Clear()

            if value = pasteEnd[0] then held.Add value else keep value

            false

    /// Parse complete input from `pending`, leaving an incomplete tail.
    let parse (events: List<InputEvent>) (final: bool) =
        let mutable index = 0
        let mutable incomplete = false

        let emit event = events.Add event

        while not incomplete && index < pending.Count do
            if discardingCsi then
                let value = pending[index]

                if value >= 0x40uy && value <= 0x7Euy then
                    discardingCsi <- false
                    index <- index + 1
                elif value >= 0x20uy && value <= 0x3Fuy then
                    index <- index + 1
                else
                    discardingCsi <- false
            elif pasting then
                // Paste content is raw: no key, mouse, or reply decoding.
                let finished = pasteByte pending[index]
                index <- index + 1

                if finished then
                    let text = decodeText paste 0 paste.Count
                    paste.Clear()

                    if paste.Capacity > 65_536 then
                        paste.Capacity <- 0

                    held.Clear()
                    pasting <- false

                    emit (Paste(if pasteOverflow then text + "�" else text))

                    pasteOverflow <- false
            else
                let value = pending[index]

                if value = 0x1buy then
                    if index + 1 >= pending.Count then
                        if final then
                            emit (key Key.Escape Modifiers.None)
                            index <- index + 1
                        else
                            incomplete <- true
                    else
                        match char pending[index + 1] with
                        | '[' ->
                            let mutable j = index + 2
                            let mutable marker = '\000'

                            if j < pending.Count && (pending[j] >= 0x3cuy && pending[j] <= 0x3fuy) then
                                marker <- char pending[j]
                                j <- j + 1

                            let parameterStart = j

                            while j < pending.Count && pending[j] >= 0x30uy && pending[j] <= 0x3fuy do
                                j <- j + 1

                            let intermediateStart = j

                            while j < pending.Count && pending[j] >= 0x20uy && pending[j] <= 0x2fuy do
                                j <- j + 1

                            if j >= pending.Count then
                                if j - index > 256 then
                                    discardingCsi <- not final
                                    index <- j
                                elif final then
                                    emit (key (Key.Character "[") Modifiers.Alt)
                                    index <- index + 2
                                else
                                    incomplete <- true
                            else
                                let parameters =
                                    decodeText pending parameterStart (intermediateStart - parameterStart)

                                let intermediates = decodeText pending intermediateStart (j - intermediateStart)
                                let finalByte = char pending[j]
                                index <- j + 1

                                if marker = '\000' && finalByte = '~' && parameters = "200" then
                                    pasting <- true
                                    paste.Clear()
                                elif finalByte >= '@' && finalByte <= '~' then
                                    csi marker parameters intermediates finalByte |> Option.iter emit
                        | 'O' ->
                            if index + 2 >= pending.Count then
                                if final then
                                    emit (key (Key.Character "O") Modifiers.Alt)
                                    index <- index + 2
                                else
                                    incomplete <- true
                            else
                                match letterKey (char pending[index + 2]) with
                                | Some found -> emit (key found Modifiers.None)
                                | None -> ()

                                index <- index + 3
                        | '_' when index + 2 >= pending.Count && not final ->
                            // Wait briefly to distinguish Alt+_ from a Kitty graphics APC (\x1b_G...\x1b\\).
                            incomplete <- true
                        | ']'
                        | 'P' as introducer ->
                            // OSC ends with BEL or ST; DCS ends with ST.
                            let mutable j = index + 2
                            let mutable ending = -1
                            let mutable terminatorLength = 0

                            while ending < 0 && j < pending.Count do
                                if pending[j] = 0x07uy && introducer = ']' then
                                    ending <- j
                                    terminatorLength <- 1
                                elif pending[j] = 0x1buy && j + 1 < pending.Count && pending[j + 1] = byte '\\' then
                                    ending <- j
                                    terminatorLength <- 2
                                else
                                    j <- j + 1

                            if ending < 0 then
                                if final || pending.Count - index > 8192 then
                                    // An unterminated string is dropped rather than read as keys.
                                    index <- pending.Count
                                else
                                    incomplete <- true
                            else
                                let body = decodeText pending (index + 2) (ending - index - 2)
                                index <- ending + terminatorLength

                                if introducer = ']' then
                                    osc body |> Option.iter emit
                                elif body.StartsWith(">|", StringComparison.Ordinal) then
                                    emit (Reply(TerminalName(body.Substring 2)))
                        | '_' when index + 2 < pending.Count && pending[index + 2] = byte 'G' ->
                            // Kitty graphics APC (\x1b_G...\x1b\\) ends with ST.
                            let mutable j = index + 3
                            let mutable ending = -1

                            while ending < 0 && j < pending.Count do
                                if pending[j] = 0x1buy && j + 1 < pending.Count && pending[j + 1] = byte '\\' then
                                    ending <- j
                                else
                                    j <- j + 1

                            if ending < 0 then
                                if final || pending.Count - index > 8192 then
                                    index <- pending.Count
                                else
                                    incomplete <- true
                            else
                                let body = decodeText pending (index + 2) (ending - index - 2)
                                index <- ending + 2

                                if
                                    body.StartsWith("Gi=31;", StringComparison.Ordinal)
                                    && body.EndsWith(";OK", StringComparison.Ordinal)
                                then
                                    emit (Reply KittyGraphicsSupported)
                        | _ ->
                            // Escape followed by a key is Alt with that key.
                            let next = pending[index + 1]

                            if next < 0x20uy || next = 0x7fuy then
                                emit (controlKey next Modifiers.Alt)
                                index <- index + 2
                            else
                                let length = sequenceLength next

                                if index + 1 + length > pending.Count && not final then
                                    incomplete <- true
                                else
                                    let count = min length (pending.Count - index - 1)
                                    let text = decodeText pending (index + 1) count

                                    emit (
                                        key
                                            (if text = " " then
                                                 Key.Space
                                             else
                                                 Key.Character(KeyChord.character text))
                                            Modifiers.Alt
                                    )

                                    index <- index + 1 + count
                elif value < 0x20uy || value = 0x7fuy then
                    emit (controlKey value Modifiers.None)
                    index <- index + 1
                else
                    // A run of printable text, up to the next control byte.
                    let mutable j = index

                    while j < pending.Count && pending[j] >= 0x20uy && pending[j] <> 0x7fuy do
                        j <- j + 1

                    // Keep a character split across reads for the next chunk.
                    let mutable complete = j

                    if j = pending.Count && not final then
                        let mutable lead = j - 1

                        while lead > index && pending[lead] >= 0x80uy && pending[lead] < 0xC0uy do
                            lead <- lead - 1

                        if
                            lead >= index
                            && pending[lead] >= 0xC0uy
                            && lead + sequenceLength pending[lead] > j
                        then
                            complete <- lead

                    if complete = index then
                        incomplete <- true
                    else
                        emit (TextInput(decodeText pending index (complete - index)))
                        index <- complete

        if final then
            discardingCsi <- false

        pending.RemoveRange(0, index)

    /// Decode a chunk of input. Returns the events it completes.
    member _.Feed(bytes: ReadOnlySpan<byte>) =
        for value in bytes do
            pending.Add value

        let events = List<InputEvent>()
        parse events false
        List.ofSeq events

    /// Whether the waiting input is a key that may also begin a sequence: a lone
    /// Escape, or Alt+[, Alt+O, and Alt+_, which share the CSI, SS3, and APC
    /// introducers. A short quiet period resolves these. Longer partial
    /// sequences and UTF-8 characters wait for the rest of their bytes.
    member _.HasAmbiguousEscape =
        not pasting
        && pending.Count >= 1
        && pending[0] = 0x1buy
        && (pending.Count = 1
            || pending.Count = 2
               && (pending[1] = byte '[' || pending[1] = byte 'O' || pending[1] = byte '_'))

    /// Resolve waiting input after a quiet period: a lone Escape is the Escape
    /// key, and Escape followed by `[`, `O`, or `_` is that Alt key.
    member _.Flush() =
        let events = List<InputEvent>()

        if not pasting then
            parse events true

        List.ofSeq events
