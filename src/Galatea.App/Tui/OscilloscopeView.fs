namespace Galatea.Tui

open System
open System.Text
open Galatea.Protocol
open Galatea.Terminal

[<RequireQualifiedAccess>]
type ChoreographyState =
    | Idle
    | Thinking
    | Tool
    | Streaming
    | Question
    | Failed

    member this.name =
        match this with
        | Idle -> "Idle"
        | Thinking -> "Thinking"
        | Tool -> "Tool"
        | Streaming -> "Streaming"
        | Question -> "Question"
        | Failed -> "Failed"

/// Pure-CPU deterministic VFD Braille oscilloscope and formant waveform generator.
/// Expresses the six choreography states without GPU assets or unmanaged resources.
module OscilloscopeView =
    let choreographyWithStreaming (assistantStreamingOpt: bool option) (snapshot: ClientSnapshot) =
        let conversation = ClientState.conversation snapshot
        let sessionOpt = conversation.session |> Option.bind snapshot.sessions.TryFind

        let assistantStreaming =
            assistantStreamingOpt
            |> Option.defaultWith (fun () ->
                conversation.items
                |> Map.exists (fun _ item -> item.kind = ItemKind.Assistant && item.state = ItemState.Streaming))

        let hasQuestion = sessionOpt |> Option.bind _.question |> Option.isSome

        let hasFailure =
            sessionOpt |> Option.exists (fun s -> s.state = SessionRunState.Failed)

        let hasRunningTool =
            conversation.shellRunning.IsSome
            || (match conversation.session with
                | Some sessionId ->
                    snapshot.calls
                    |> Map.exists (fun _ call ->
                        call.session = sessionId
                        && call.state = CallRunState.Running
                        && (match call.target with
                            | CallTargetView.Model -> false
                            | _ -> true))
                | None -> false)

        let isWorking =
            sessionOpt
            |> Option.exists (fun s ->
                s.state = SessionRunState.Working
                || s.state = SessionRunState.Running
                || s.running_calls > 0)

        if hasFailure then ChoreographyState.Failed
        elif hasQuestion then ChoreographyState.Question
        elif assistantStreaming then ChoreographyState.Streaming
        elif hasRunningTool then ChoreographyState.Tool
        elif isWorking then ChoreographyState.Thinking
        else ChoreographyState.Idle

    let choreography (snapshot: ClientSnapshot) = choreographyWithStreaming None snapshot

    let private brailleBit dx dy =
        match dx, dy with
        | 0, 0 -> 0x01
        | 0, 1 -> 0x02
        | 0, 2 -> 0x04
        | 0, 3 -> 0x40
        | 1, 0 -> 0x08
        | 1, 1 -> 0x10
        | 1, 2 -> 0x20
        | _ -> 0x80

    let private sampleCarrier (state: ChoreographyState) (phase: float) (u: float) =
        let tau = Math.PI * 2.0

        match state with
        | ChoreographyState.Idle
        | ChoreographyState.Tool ->
            let envelope = Math.Sin(Math.PI * u)

            envelope
            * (0.58 * Math.Sin(tau * 1.5 * u + phase)
               + 0.22 * Math.Sin(tau * 4.5 * u - phase * 0.5))
        | ChoreographyState.Thinking ->
            let modWave = Math.Sin(tau * 2.0 * u - phase * 1.3)

            0.78
            * Math.Sin(tau * 2.5 * u + phase * 0.9 + 1.15 * modWave)
            * Math.Sin(Math.PI * u)
        | ChoreographyState.Streaming ->
            let env = 0.35 + 0.65 * Math.Sin(Math.PI * u)

            let formant =
                0.50 * Math.Sin(tau * 3.0 * u - phase * 1.4)
                + 0.30 * Math.Sin(tau * 7.0 * u + phase * 2.1)
                + 0.20 * Math.Cos(tau * 11.0 * u - phase * 0.7)

            Math.Clamp(env * formant, -0.95, 0.95)
        | ChoreographyState.Question ->
            let env = Math.Sin(Math.PI * u)

            env
            * (0.52 * Math.Sin(tau * 1.0 * u + phase * 0.5)
               + 0.34 * Math.Sin(tau * 1.5 * u - phase * 0.5))
        | ChoreographyState.Failed ->
            let decay = Math.Exp(-2.4 * u)
            let saw = 2.0 * ((u * 5.0 + phase / tau) - Math.Floor(0.5 + u * 5.0 + phase / tau))
            Math.Clamp(decay * saw * 0.92, -0.92, 0.92)

    let private sampleWave (state: ChoreographyState) (pulseFrame: int) (u: float) =
        let phase = float pulseFrame * 0.42

        match state with
        | ChoreographyState.Tool ->
            let stepIndex = int (Math.Floor(u * 16.0))
            let gate = ((stepIndex + abs pulseFrame) * 7 + 3) % 11
            let level = (float gate / 5.0 - 1.0) * 0.82
            Math.Clamp(Math.Round(level * 4.0) / 4.0, -0.88, 0.88)
        | _ -> sampleCarrier state phase u

    /// Render a multi-row VFD waveform block as styled spans per row.
    /// Degrades to stepped ASCII bars when `simpleSymbols = true`.
    let renderRows
        (palette: TerminalPalette)
        (simpleSymbols: bool)
        (state: ChoreographyState)
        (pulseFrame: int)
        (columns: int)
        (rows: int)
        : Span list array =
        let width = max 8 columns
        let height = max 3 rows

        let primaryColor =
            match state with
            | ChoreographyState.Failed -> palette.Error
            | ChoreographyState.Question -> palette.SecondaryAccent
            | _ -> palette.Accent

        let secondaryColor =
            match state with
            | ChoreographyState.Failed -> palette.Attention
            | ChoreographyState.Streaming
            | ChoreographyState.Tool -> palette.SecondaryAccent
            | _ -> palette.Muted

        if simpleSymbols then
            let mid = height / 2
            let grid = Array.init height (fun _ -> Array.create width ' ')

            for x = 0 to width - 1 do
                grid[mid][x] <- '-'
                let u = if width <= 1 then 0.5 else float x / float (width - 1)
                let yNorm = sampleWave state pulseFrame u

                let row =
                    Math.Clamp(int (Math.Round((0.5 - yNorm * 0.45) * float (height - 1))), 0, height - 1)

                grid[row][x] <-
                    if row = mid then '='
                    elif row < mid then '^'
                    else 'v'

            grid
            |> Array.mapi (fun r line ->
                let s = String(line)

                let color = if r = mid then secondaryColor else primaryColor

                [ Ui.span s (TerminalTheme.foreground color) ])
        else
            let subW = width * 2
            let subH = height * 4
            let carrierMasks = Array2D.zeroCreate<int> height width
            let axisMasks = Array2D.zeroCreate<int> height width
            let centerSubY = subH / 2
            let mutable prevSubY = -1

            for sx = 0 to subW - 1 do
                let cx = sx / 2
                let dx = sx &&& 1

                if sx % 4 = 0 then
                    let ay = centerSubY / 4
                    let ady = centerSubY &&& 3
                    axisMasks[ay, cx] <- axisMasks[ay, cx] ||| brailleBit dx ady

                let u = if subW <= 1 then 0.5 else float sx / float (subW - 1)
                let yNorm = sampleWave state pulseFrame u

                let sy =
                    Math.Clamp(int (Math.Round((0.5 - yNorm * 0.44) * float (subH - 1))), 0, subH - 1)

                let yLo, yHi =
                    if prevSubY < 0 then
                        sy, sy
                    else
                        min prevSubY sy, max prevSubY sy

                for plotY = yLo to yHi do
                    let cy = plotY / 4
                    let dy = plotY &&& 3
                    carrierMasks[cy, cx] <- carrierMasks[cy, cx] ||| brailleBit dx dy

                prevSubY <- sy

            Array.init height (fun r ->
                let spans = ResizeArray<Color * StringBuilder>()

                let append color (ch: char) =
                    if spans.Count > 0 && fst spans[spans.Count - 1] = color then
                        (snd spans[spans.Count - 1]).Append(ch) |> ignore
                    else
                        let sb = StringBuilder()
                        sb.Append(ch) |> ignore
                        spans.Add(color, sb)

                for c = 0 to width - 1 do
                    let cMask = carrierMasks[r, c]
                    let aMask = axisMasks[r, c]

                    if cMask <> 0 then
                        let combined = cMask ||| aMask

                        let cellColor =
                            if
                                (state = ChoreographyState.Streaming || state = ChoreographyState.Tool)
                                && (c + abs pulseFrame) % 9 = 0
                            then
                                secondaryColor
                            else
                                primaryColor

                        append cellColor (char (0x2800 + combined))
                    elif aMask <> 0 then
                        append palette.Hairline (char (0x2800 + aMask))
                    else
                        append palette.Muted ' '

                spans
                |> Seq.map (fun (color, sb) -> Ui.span (sb.ToString()) (TerminalTheme.foreground color))
                |> Seq.toList)

    /// Compact 8-cell inline formant strip for headers and spine tips when no GPU stage is active.
    let compactStrip (simpleSymbols: bool) (state: ChoreographyState) (pulseFrame: int) =
        let width = 8

        if simpleSymbols then
            let chars =
                Array.init width (fun i ->
                    let u = float i / float (width - 1)
                    let v = abs (sampleWave state pulseFrame u)

                    if v >= 0.65 then '#'
                    elif v >= 0.35 then '='
                    elif v >= 0.15 then ':'
                    else '.')

            String(chars)
        else
            let bars = [| '⡀'; '⡄'; '⡆'; '⡇'; '⣇'; '⣧'; '⣷'; '⣿' |]

            let chars =
                Array.init width (fun i ->
                    let u = float i / float (width - 1)
                    let v = Math.Clamp(abs (sampleWave state pulseFrame u), 0.0, 1.0)

                    let idx =
                        Math.Clamp(int (Math.Round(v * float (bars.Length - 1))), 0, bars.Length - 1)

                    bars[idx])

            String(chars)
