namespace Galatea.Tui

open System
open System.Buffers
open System.Runtime.CompilerServices
open System.Runtime.InteropServices
open System.Text

[<RequireQualifiedAccess>]
type private CaptureState =
    | Normal
    | Escape
    | Csi
    | Osc
    | OscEscape
    | ControlString
    | ControlStringEscape
    | EscapeParameter

[<Struct; InlineArray(2)>]
type private CaptureUtf16 =
    val mutable first: char

/// Bounded readable text from process output. Control sequences and screen
/// rewrites never become executable terminal output or a fabricated transcript.
type TerminalOutputCapture(?maximumBytes: int) =
    let maximumBytes = defaultArg maximumBytes 262144

    do
        if maximumBytes < 1 then
            invalidArg (nameof maximumBytes) "Capture limit must be positive."

    let output = StringBuilder()
    let line = ResizeArray<Rune>()
    let utf8 = Array.zeroCreate<byte> 4
    let mutable utf8Count = 0
    let escape = StringBuilder()
    let mutable outputBytes = 0
    let mutable lineBytes = 0
    let mutable cursor = 0
    let mutable plainLine = true
    let mutable expectedUtf8 = 0
    let mutable state = CaptureState.Normal
    let mutable alternateScreen = false
    let mutable omitMain = false
    let mutable truncated = false
    let mutable screenOmitted = false
    let mutable partial = false
    let mutable completed: string option = None

    let space = Rune(' ')

    let clearLine () =
        line.Clear()
        lineBytes <- 0
        cursor <- 0
        plainLine <- true

    let appendLine (target: StringBuilder) =
        let mutable storage = CaptureUtf16()
        let buffer = MemoryMarshal.CreateSpan(&storage.first, 2)

        for rune in line do
            let length = rune.EncodeToUtf16 buffer
            target.Append(buffer.Slice(0, length)) |> ignore

    let flushLine newline =
        if not omitMain then
            appendLine output

            outputBytes <- outputBytes + lineBytes

            if newline then
                if outputBytes < maximumBytes then
                    output.Append '\n' |> ignore
                    outputBytes <- outputBytes + 1
                else
                    truncated <- true

        clearLine ()

    let omitAmbiguousScreen () =
        partial <- true
        omitMain <- true
        output.Clear() |> ignore
        outputBytes <- 0
        clearLine ()

    let writeText (value: Rune) =
        if not alternateScreen && not omitMain then
            let valueBytes = value.Utf8SequenceLength
            let plain = value.Value >= 0x20 && value.Value <= 0x7e

            if cursor < line.Count && (not plainLine || not plain) then
                // Rune indexes match terminal columns only for plain progress text.
                // Preserve the partial-capture contract instead of guessing Unicode rewrites.
                omitAmbiguousScreen ()
            elif cursor < line.Count then
                let oldBytes = line[cursor].Utf8SequenceLength

                if outputBytes + lineBytes - oldBytes + valueBytes <= maximumBytes then
                    line[cursor] <- value
                    lineBytes <- lineBytes - oldBytes + valueBytes
                else
                    truncated <- true
            elif outputBytes + lineBytes + valueBytes <= maximumBytes then
                line.Add value
                lineBytes <- lineBytes + valueBytes
            else
                truncated <- true

            plainLine <- plainLine && plain

            // Keep state bounded even when a command emits an unlimited line.
            if cursor < maximumBytes then
                cursor <- cursor + 1

    let writeRune (value: Rune) =
        let code = value.Value

        if code >= 0x80 && code <= 0x9f then
            // UTF-8 encoded C1 controls may still be interpreted by a
            // terminal. Their screen effect is unknowable without emulation.
            omitAmbiguousScreen ()
        elif code >= 0x202a && code <= 0x202e || code >= 0x2066 && code <= 0x2069 then
            partial <- true
        else
            writeText value

    let replacement () =
        partial <- true
        writeRune Rune.ReplacementChar

    let finishUtf8 () =
        let mutable rune = Rune.ReplacementChar
        let mutable consumed = 0

        if Rune.DecodeFromUtf8(utf8.AsSpan(0, utf8Count), &rune, &consumed) = OperationStatus.Done then
            writeRune rune
        else
            replacement ()

        utf8Count <- 0
        expectedUtf8 <- 0

    let appendUtf8 value =
        utf8[utf8Count] <- value
        utf8Count <- utf8Count + 1

    let eraseLine parameters =
        if not alternateScreen && not omitMain then
            match parameters with
            | _ when not plainLine -> omitAmbiguousScreen ()
            | ""
            | "0" ->
                while line.Count > cursor do
                    let last = line.Count - 1
                    lineBytes <- lineBytes - line[last].Utf8SequenceLength
                    line.RemoveAt last
            | "1" ->
                for index = 0 to min cursor (line.Count - 1) do
                    lineBytes <- lineBytes - line[index].Utf8SequenceLength + 1
                    line[index] <- space
            | "2" ->
                // EL erases cells without moving the terminal cursor.
                let column = cursor
                clearLine ()

                for _ = 1 to column do
                    writeText space
            | _ -> omitAmbiguousScreen ()

    let csi (parameters: string) (finalByte: char) =
        if
            (finalByte = 'h' || finalByte = 'l')
            && parameters.StartsWith("?", StringComparison.Ordinal)
        then
            let modes = parameters.Substring(1).Split(';')

            let harmless mode =
                mode = "25"
                || mode = "1000"
                || mode = "1002"
                || mode = "1003"
                || mode = "1006"
                || mode = "2004"
                || mode = "2026"
                || mode = "2031"

            if
                modes
                |> Array.exists (fun mode -> mode = "1049" || mode = "1047" || mode = "47")
            then
                if finalByte = 'h' then
                    alternateScreen <- true
                    screenOmitted <- true
                else
                    alternateScreen <- false
            elif not alternateScreen && not (modes |> Array.forall harmless) then
                omitAmbiguousScreen ()
        elif alternateScreen then
            ()
        else
            match finalByte with
            | 'm' // SGR styling
            | 'n' // device status query
            | 'c' // device attributes query
            | 'q' -> () // cursor style
            | 'K' -> eraseLine parameters
            | _ -> omitAmbiguousScreen ()

    let rec feedNormal (value: byte) =
        if expectedUtf8 > 0 then
            if value >= 0x80uy && value <= 0xbfuy then
                appendUtf8 value

                if utf8Count = expectedUtf8 then
                    finishUtf8 ()
            else
                replacement ()
                utf8Count <- 0
                expectedUtf8 <- 0
                feedNormal value
        elif value >= 0x80uy then
            if value <= 0x9fuy then
                // An unencoded C1 byte can start CSI/OSC or another control.
                // Suppress the rest rather than print its unknown payload.
                omitAmbiguousScreen ()
            else
                expectedUtf8 <-
                    if value >= 0xc2uy && value <= 0xdfuy then 2
                    elif value >= 0xe0uy && value <= 0xefuy then 3
                    elif value >= 0xf0uy && value <= 0xf4uy then 4
                    else 0

                if expectedUtf8 = 0 then
                    replacement ()
                else
                    appendUtf8 value
        else
            match value with
            | 0x1buy -> state <- CaptureState.Escape
            | 0x0auy ->
                if not alternateScreen then
                    flushLine true
            | 0x0duy ->
                if not alternateScreen then
                    cursor <- 0
            | 0x08uy ->
                if not alternateScreen then
                    cursor <- max 0 (cursor - 1)
            | 0x09uy ->
                if not alternateScreen && not omitMain then
                    if plainLine then
                        let target = cursor + 8 - cursor % 8
                        let padding = max 0 (target - line.Count)
                        cursor <- line.Count

                        for _ = 1 to padding do
                            writeText space

                        cursor <- min maximumBytes target
                    else
                        omitAmbiguousScreen ()
            | control when control < 0x20uy || control = 0x7fuy -> partial <- true
            | printable -> writeText (Rune(char printable))

    let feedByte (value: byte) =
        match state with
        | CaptureState.Normal -> feedNormal value
        | CaptureState.Escape ->
            state <- CaptureState.Normal

            match value with
            | 0x5buy ->
                escape.Clear() |> ignore
                state <- CaptureState.Csi
            | 0x5duy -> state <- CaptureState.Osc
            | 0x50uy ->
                screenOmitted <- true
                partial <- true
                state <- CaptureState.ControlString
            | 0x58uy
            | 0x5euy
            | 0x5fuy ->
                partial <- true
                state <- CaptureState.ControlString
            | 0x28uy
            | 0x29uy
            | 0x23uy ->
                if not alternateScreen then
                    omitAmbiguousScreen ()

                state <- CaptureState.EscapeParameter
            | 0x3duy
            | 0x3euy
            | 0x5cuy -> ()
            | _ ->
                if not alternateScreen then
                    omitAmbiguousScreen ()
        | CaptureState.Csi ->
            if value >= 0x40uy && value <= 0x7euy then
                state <- CaptureState.Normal
                csi (escape.ToString()) (char value)
            elif value = 0x1buy then
                partial <- true
                state <- CaptureState.Escape
            elif escape.Length < 64 && value >= 0x20uy && value <= 0x3fuy then
                escape.Append(char value) |> ignore
            else
                partial <- true

                if not alternateScreen then
                    omitAmbiguousScreen ()
        // Keep discarding until the CSI's final byte.
        | CaptureState.Osc ->
            if value = 0x07uy then
                state <- CaptureState.Normal
            elif value = 0x1buy then
                state <- CaptureState.OscEscape
        | CaptureState.OscEscape ->
            if value = 0x5cuy then
                state <- CaptureState.Normal
            elif value = 0x07uy then
                state <- CaptureState.Normal
            elif value <> 0x1buy then
                state <- CaptureState.Osc
        | CaptureState.ControlString ->
            if value = 0x1buy then
                state <- CaptureState.ControlStringEscape
        | CaptureState.ControlStringEscape ->
            if value = 0x5cuy then
                state <- CaptureState.Normal
            elif value <> 0x1buy then
                state <- CaptureState.ControlString
        | CaptureState.EscapeParameter -> state <- CaptureState.Normal

    member _.Feed(bytes: ReadOnlyMemory<byte>) =
        if completed.IsSome then
            invalidOp "Output capture is complete."

        for value in bytes.Span do
            feedByte value

    member this.Feed(bytes: byte array) = this.Feed(ReadOnlyMemory<byte>(bytes))

    member this.Feed(bytes: byte array, count: int) =
        this.Feed(ReadOnlyMemory<byte>(bytes, 0, count))

    /// A non-finalizing snapshot for rate-limited live previews.
    member _.Text =
        match completed with
        | Some value -> value
        | None when line.Count = 0 -> output.ToString()
        | None ->
            let preview = StringBuilder(output.Length + lineBytes)
            preview.Append(output) |> ignore
            appendLine preview
            preview.ToString()

    member _.Complete() =
        match completed with
        | Some value -> value
        | None ->
            if expectedUtf8 > 0 then
                replacement ()
                utf8Count <- 0
                expectedUtf8 <- 0

            if state <> CaptureState.Normal then
                partial <- true

            flushLine false
            let value = output.ToString()
            completed <- Some value
            value

    member _.Truncated = truncated
    member _.ScreenOmitted = screenOmitted
    member _.Partial = partial
