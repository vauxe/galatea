#I "../src/Galatea.Tui/bin/Debug/net10.0"
#I "../src/Galatea.App/bin/Debug/net10.0"
#r "Markdig.dll"
#r "Galatea.Terminal.dll"
#r "Galatea.Protocol.dll"
#r "Galatea.Tui.dll"

open System
open System.Diagnostics
open System.IO
open System.Net
open System.Net.Sockets
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui

// This measures emitted frames replayed by the in-memory terminal, not pixels,
// independent font widths, or an operating-system clipboard. No model is used.
let rawArguments = fsi.CommandLineArgs |> Array.skip 1 |> Array.toList

let requestedOutput, arguments =
    match rawArguments with
    | path :: rest when not (path.StartsWith("--", StringComparison.Ordinal)) -> Some path, rest
    | rest -> None, rest

let rec options values arguments =
    match arguments with
    | [] -> values
    | name :: value :: rest when List.contains name [ "--messages"; "--message-chars"; "--tail-rows"; "--samples" ] ->
        let number = Int32.Parse value

        if number < 1 then
            invalidArg name "Expected a positive integer."

        options (Map.add name number values) rest
    | _ ->
        failwith
            "Usage: dotnet fsi eval/tui-acceptance.fsx [new-output-directory] [--messages N] [--message-chars N] [--tail-rows N] [--samples N]"

let settings = options Map.empty arguments

let setting name fallback =
    settings.TryFind name |> Option.defaultValue fallback

let messageCount = setting "--messages" 1000
let messageChars = setting "--message-chars" 0
let tailRows = setting "--tail-rows" 400
let sampleCount = setting "--samples" 60

let output =
    requestedOutput
    |> Option.map Path.GetFullPath
    |> Option.defaultWith (fun () ->
        Path.Combine(Path.GetTempPath(), "galatea-tui-accept-" + Guid.NewGuid().ToString("N")))

if
    Directory.Exists output
    && not (Directory.EnumerateFileSystemEntries(output) |> Seq.isEmpty)
then
    failwith "Acceptance artifacts need a new or empty directory."

Directory.CreateDirectory output |> ignore
let wait (work: Task<'a>) = work.GetAwaiter().GetResult()
let waitUnit (work: Task) = work.GetAwaiter().GetResult()

let assertThat condition message =
    if not condition then
        failwith message

let device = TestTerminalDevice(120, 40, background = (24uy, 24uy, 24uy))
let mutable host: UiApp option = None

let editor () =
    host
    |> Option.bind _.FocusedEditor
    |> Option.map (fun (value, _) -> value.Text, value.Cursor)

let until description condition =
    let timer = Stopwatch.StartNew()

    while not (condition ()) do
        if timer.Elapsed.TotalSeconds > 10. then
            failwithf "Timed out: %s\n%s" description device.Text

        Thread.Sleep 1

let visible text =
    until text (fun () -> device.Contains text)

let push text = device.Push text

let click (text: string) =
    let rows = device.Text.Split('\n')

    let y =
        rows
        |> Array.findIndex (fun row -> row.Contains(text, StringComparison.Ordinal))

    let x = rows[y].IndexOf(text, StringComparison.Ordinal) + 1
    push (sprintf "\u001b[<0;%d;%dM\u001b[<0;%d;%dm" x (y + 1) x (y + 1))

let composerBounds () =
    host
    |> Option.bind (fun app -> app.Bounds "composer")
    |> Option.defaultWith (fun () -> failwith "Composer bounds are unavailable")

let clickComposer () =
    let bounds = composerBounds ()
    let x, y = bounds.X + 1, bounds.Y + 1
    push (sprintf "\u001b[<0;%d;%dM\u001b[<0;%d;%dm" x y x y)

let composerFrame width height =
    let supporting = host |> Option.bind (fun app -> app.Bounds "footer.supporting")
    let padding = host |> Option.bind (fun app -> app.Bounds "footer.padding")
    let gap = if height >= 12 then 1 else 0

    match
        host |> Option.bind (fun app -> app.Bounds "composer"), host |> Option.bind (fun app -> app.Bounds "status")
    with
    | Some composer, Some context ->
        let footerFits =
            context.Height = 1
            && (match supporting with
                | None -> context.Y + 1 = height - gap
                | Some row -> row.Y = context.Y + 1 && row.Height = 1 && row.Y + 1 = height - gap)
            && (match padding with
                | None -> gap = 0
                | Some row -> row.Y = height - gap && row.Height = gap)

        device.Read(fun screen ->
            screen.Width = width
            && screen.Height = height
            && footerFits
            && composer.X = 0
            && composer.Width = width
            && composer.Height >= 1
            && composer.Height <= 6
            && composer.Y + composer.Height + gap = context.Y
            && screen[composer.X, composer.Y].Text = ">"
            && (gap = 0
                || ([ composer.Y - 1; composer.Y + composer.Height ]
                    |> List.forall (fun y ->
                        [ 0 .. width - 1 ]
                        |> List.forall (fun x ->
                            let text = screen[x, y].Text
                            String.IsNullOrWhiteSpace text || text = "─" || text = "-"))))
            && ([ height - gap .. height - 1 ]
                |> List.forall (fun y ->
                    [ 0 .. width - 1 ]
                    |> List.forall (fun x -> String.IsNullOrWhiteSpace screen[x, y].Text)))
            && ([ composer.Y .. composer.Y + composer.Height - 1 ]
                |> List.forall (fun y -> screen[composer.X, y].Text <> "╭" && screen[composer.X, y].Text <> "+")))
    | _ -> false

let clickDisclosure (text: string) =
    let rows = device.Text.Split('\n')

    let y =
        rows
        |> Array.findIndex (fun row -> row.Contains(text, StringComparison.Ordinal))

    let label = rows[y].IndexOf(text, StringComparison.Ordinal)

    let marker =
        rows[y].Substring(0, label)
        |> Seq.tryFindIndex (fun glyph -> glyph = '▸' || glyph = '▾' || glyph = '[' || glyph = '>' || glyph = 'v')
        |> Option.defaultWith (fun () -> failwithf "No disclosure marker before %s on row %d" text y)

    let x = marker + 1
    push (sprintf "\u001b[<0;%d;%dM\u001b[<0;%d;%dm" x (y + 1) x (y + 1))

let cssColor =
    function
    | Default -> "inherit"
    | Rgb(r, g, b) -> sprintf "rgb(%d,%d,%d)" r g b
    | Indexed index ->
        let r, g, b = ColorPalette.rgbOfIndex index
        sprintf "rgb(%d,%d,%d)" r g b

let capture name =
    let text, html =
        device.Read(fun screen ->
            let body = StringBuilder()

            for y = 0 to screen.Height - 1 do
                body.Append("<div>") |> ignore

                for x = 0 to screen.Width - 1 do
                    let cell = screen[x, y]

                    if cell.Width > 0 then
                        let foreground =
                            if cell.Style.Foreground = Default then
                                "#eeeeee"
                            else
                                cssColor cell.Style.Foreground

                        let background =
                            if cell.Style.Background = Default then
                                "#181818"
                            else
                                cssColor cell.Style.Background

                        let foreground, background =
                            if cell.Style.Attributes.HasFlag TextAttributes.Reverse then
                                background, foreground
                            else
                                foreground, background

                        let attributes =
                            [ if cell.Style.Attributes.HasFlag TextAttributes.Bold then
                                  "font-weight:bold"
                              if cell.Style.Attributes.HasFlag TextAttributes.Italic then
                                  "font-style:italic"
                              if cell.Style.Attributes.HasFlag TextAttributes.Underline then
                                  "text-decoration:underline" ]
                            |> String.concat ";"

                        body.AppendFormat(
                            "<span style=\"display:inline-block;width:{3}ch;color:{0};background:{1};{4}\">{2}</span>",
                            foreground,
                            background,
                            WebUtility.HtmlEncode cell.Text,
                            cell.Width,
                            attributes
                        )
                        |> ignore

                body.Append("</div>") |> ignore

            screen.Text,
            "<!doctype html><meta charset=utf-8><title>Galatea synthetic frame</title>"
            + "<body style='background:#181818;color:#eee'><p>Synthetic cell replay; not real-terminal acceptance.</p>"
            + "<pre style='font:14px monospace;line-height:1.3'>"
            + body.ToString()
            + "</pre>")

    File.WriteAllText(Path.Combine(output, name + ".txt"), text)
    File.WriteAllText(Path.Combine(output, name + ".html"), html)

type Measurement =
    { workload: string
      interaction: string
      samples: int
      median_ms: float
      p95_ms: float
      maximum_ms: float
      allocated_bytes: int64
      managed_bytes: int64
      working_set_bytes: int64
      peak_working_set_bytes: int64
      gen0_collections: int
      gen1_collections: int
      gen2_collections: int }

let measurements = ResizeArray<Measurement>()

let measureAfter workload interaction count prepare action =
    let count = min count sampleCount
    let before = GC.GetTotalAllocatedBytes true

    let collections =
        [| for generation = 0 to 2 do
               GC.CollectionCount generation |]

    let samples =
        Array.init count (fun index ->
            prepare ()
            let timer = Stopwatch.StartNew()
            action index
            timer.Elapsed.TotalMilliseconds)
        |> Array.sort

    use probeProcess = Process.GetCurrentProcess()

    let result =
        { workload = workload
          interaction = interaction
          samples = count
          median_ms = samples[count / 2]
          p95_ms = samples[int (ceil (float count * 0.95)) - 1]
          maximum_ms = samples[count - 1]
          allocated_bytes = GC.GetTotalAllocatedBytes(true) - before
          managed_bytes = GC.GetTotalMemory false
          working_set_bytes = probeProcess.WorkingSet64
          peak_working_set_bytes = probeProcess.PeakWorkingSet64
          gen0_collections = GC.CollectionCount 0 - collections[0]
          gen1_collections = GC.CollectionCount 1 - collections[1]
          gen2_collections = GC.CollectionCount 2 - collections[2] }

    measurements.Add result

    File.WriteAllText(
        Path.Combine(output, "partial-measurements.json"),
        JsonSerializer.Serialize(measurements, JsonSerializerOptions(WriteIndented = true))
    )

    printfn
        "%s: n=%d P95=%.2fms max=%.2fms RSS=%.1fMiB allocated=%.1fMiB"
        interaction
        count
        result.p95_ms
        result.maximum_ms
        (float result.working_set_bytes / 1048576.)
        (float result.allocated_bytes / 1048576.)

let measure workload interaction count action =
    measureAfter workload interaction count ignore action

let run () =
    let socketPath =
        Path.Combine(Path.GetTempPath(), "gta-" + Guid.NewGuid().ToString("N") + ".sock")

    use listener =
        new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

    use cancellation = new CancellationTokenSource(TimeSpan.FromMinutes 3.)

    try
        listener.Bind(UnixDomainSocketEndPoint socketPath)
        listener.Listen 1

        let connecting =
            Connection.Connect(socketPath, output, (fun () -> failwith "Unexpected launch"), cancellation.Token)

        use peer = listener.Accept()
        use stream = new NetworkStream(peer, false)
        use reader = new StreamReader(stream, Encoding.UTF8, false, 4096, true)
        use writer = new StreamWriter(stream, UTF8Encoding(false), 4096, true)
        writer.AutoFlush <- true
        let writeGate = obj ()

        let send notification =
            lock writeGate (fun () -> writer.WriteLine(Protocol.encode notification))

        let query kind id json =
            use parsed = JsonDocument.Parse(json: string)
            send (Notification.Query(kind, id, parsed.RootElement))

        let read () =
            match reader.ReadLine() |> Protocol.decode 1048576 with
            | Ok request -> request
            | Error error -> failwithf "Invalid request: %A" error

        let initialize = read ()
        query "ready" (Request.id initialize) "{}"
        let connection = wait connecting

        let server =
            Task.Run(fun () ->
                try
                    while not cancellation.IsCancellationRequested do
                        match read () with
                        | Request.Settings(id, _) ->
                            query
                                "settings"
                                id
                                """{"version":"v1","effective":{"kind":"stub","model":"echo"},"saved":{"kind":"stub","model":"echo"},"model_choices":["echo"],"reasoning_choices":[],"local":{"saved_enabled":true}}"""
                        | Request.Recall(id, _) -> query "recall" id """{"entries":[],"cursor":null}"""
                        | request -> failwithf "Unexpected request: %A" request
                with _ when cancellation.IsCancellationRequested ->
                    ())

        let running =
            TerminalClient.runWith
                (device :> ITerminalDevice)
                (fun app -> host <- Some app)
                (fun _ -> Ok())
                output
                "main"
                connection
                cancellation.Token

        try
            visible "Describe what you want to do."
            until "composer" (fun () -> editor().IsSome)
            capture "startup-120x40"

            let editing workload =
                measure workload "raw input push to replayed composer text" 60 (fun index ->
                    let expected = String.replicate (index + 1) "x"
                    push "x"

                    until "edited frame" (fun () ->
                        editor () = Some(expected, expected.Length) && device.Contains expected))

                push "\u0001\u000b"
                until "empty draft" (fun () -> editor () = Some("", 0))

            editing "empty history; 120x40"

            send (
                Notification.Session
                    { session = "acceptance"
                      selector = "main"
                      title = Some "验收 · repeated title"
                      preview = ""
                      parent = None
                      state = "idle"
                      goal = None
                      binding =
                        { model = "echo"
                          reasoning_effort = None
                          workdir = output
                          tools = []
                          read_scope = []
                          write_scope = [] }
                      budget_owner = "acceptance"
                      budget_limit = None
                      balance = None
                      tokens_charged = 0L
                      blocked_calls = []
                      running_calls = 0
                      context =
                        { estimated_tokens = None
                          window_tokens = 100000L } }
            )

            let loadedWorkload =
                sprintf "%d loaded replies; %d requested characters/reply; 120x40" messageCount messageChars

            let loadStarted = Stopwatch.StartNew()
            let mutable sourceBytes = 0L

            for index = 1 to messageCount do
                let text =
                    sprintf "History %d: 中文，保留 e\u0301 and 👩‍💻.\n\n```fsharp\nlet value = %d\n```" index index

                let padding = String.replicate (max 0 (messageChars - text.Length)) "x"
                let text = text + "\n\n" + padding
                sourceBytes <- sourceBytes + int64 (Encoding.UTF8.GetByteCount text)
                send (Notification.Reply("acceptance", "reply-" + string index, int64 index, text, None, None))

            // The final barrier follows every preload notification on the same connection.
            send (Notification.Delta("acceptance", "barrier", "barrier", false, "HISTORY_READY"))
            visible "HISTORY_READY"
            let loadMs = loadStarted.Elapsed.TotalMilliseconds
            printfn "Loaded %d replies, %d UTF-8 bytes in %.2fms" messageCount sourceBytes loadMs
            editing loadedWorkload
            let mutable beforeScroll = ""

            measureAfter
                loadedWorkload
                "wheel input to changed replayed conversation"
                30
                (fun () -> beforeScroll <- device.Text.Split('\n') |> Array.take 20 |> String.concat "\n")
                (fun index ->
                    let button = if index % 2 = 0 then 64 else 65
                    push (sprintf "\u001b[<%d;10;5M" button)

                    until "scrolled frame" (fun () ->
                        (device.Text.Split('\n') |> Array.take 20 |> String.concat "\n") <> beforeScroll))

            if device.Contains "Jump to latest" then
                click "Jump to latest"
                visible "HISTORY_READY"
                clickComposer ()
                until "composer after browsing" (fun () -> host.Value.FocusedRegion = Some "composer")

            push "resize draft"
            visible "resize draft"

            measure loadedWorkload "resize call to replayed dimensions and composer" 30 (fun index ->
                let width, height = if index % 2 = 0 then 80, 24 else 120, 40
                device.Resize(width, height)

                until "resized frame" (fun () -> composerFrame width height && editor () = Some("resize draft", 12)))

            push "\u0001\u000b"
            until "empty draft" (fun () -> editor () = Some("", 0))
            let tail = String.replicate tailRows "| 中文 e\u0301 | literal 👩‍💻 |\n"

            let tailWorkload =
                sprintf "%d replies plus %d-byte Markdown table; 120x40" messageCount (Encoding.UTF8.GetByteCount tail)

            send (
                Notification.Delta(
                    "acceptance",
                    "turn",
                    "attempt",
                    false,
                    "| Name | Value |\n| --- | --- |\n" + tail + "\n\n[stream](https://example.org"
                )
            )

            visible "stream"

            measure tailWorkload "delta write to replayed marker" 60 (fun index ->
                let marker = sprintf "sample%03d" index

                send (
                    Notification.Delta(
                        "acceptance",
                        "turn",
                        "attempt",
                        false,
                        ")\n\n" + marker + "\n\n[stream](https://example.org"
                    )
                )

                visible marker)

            let streaming =
                Task.Run(fun () ->
                    for index = 1 to 80 do
                        send (
                            Notification.Delta("acceptance", "turn", "attempt", false, sprintf ")\n\nlive%03d\n" index)
                        )

                        Thread.Sleep 20)

            editing (tailWorkload + "; concurrent deltas every 20ms")
            waitUnit streaming
            visible "live080"

            let reasoningText =
                "REASONING_PAYLOAD\n\n"
                + String.replicate 19 "A visible reasoning summary.\n"
                + "REASONING_DETAIL\n"
                + String.replicate (max 1 (tail.Length / 32)) "A retained reasoning summary.\n"

            send (Notification.Delta("acceptance", "zz-reasoning", "attempt", true, reasoningText))

            let footer = "FOLD_FOOTER"

            send (Notification.Delta("acceptance", "zzz-footer", "attempt", false, footer))
            visible "FOLD_FOOTER"
            visible "Reasoning"
            visible "REASONING_PAYLOAD"
            visible "more lines (expand)"
            click "Reasoning"
            until "reasoning text focus" (fun () -> host.Value.FocusedRegion = Some "conversation")

            assertThat
                (device.Contains "REASONING_PAYLOAD" && not (device.Contains "REASONING_DETAIL"))
                "Clicking reasoning text expanded content without the disclosure marker"

            let mutable expanded = false
            let mutable firstDisclosure = true

            let toggleReasoning () =
                if firstDisclosure then
                    clickDisclosure "Reasoning"
                    firstDisclosure <- false
                else
                    push "\r"

            measureAfter
                (sprintf "%d replies plus %d-byte reasoning" messageCount (Encoding.UTF8.GetByteCount reasoningText))
                "reasoning disclosure to expanded replayed content"
                20
                (fun () ->
                    if expanded then
                        toggleReasoning ()

                        until "reasoning preview restored" (fun () ->
                            device.Contains "REASONING_PAYLOAD" && not (device.Contains "REASONING_DETAIL"))

                        expanded <- false)
                (fun _ ->
                    toggleReasoning ()
                    visible "REASONING_DETAIL"
                    expanded <- true)

            toggleReasoning ()

            until "reasoning preview restored" (fun () ->
                device.Contains "REASONING_PAYLOAD" && not (device.Contains "REASONING_DETAIL"))

            if device.Contains "Jump to latest" then
                click "Jump to latest"

            clickComposer ()
            until "composer after details" (fun () -> host.Value.FocusedRegion = Some "composer")

            let back () =
                if host.Value.FocusedRegion <> Some "composer" then
                    push "\u001b"
                    until "composer return" (fun () -> host.Value.FocusedRegion = Some "composer")

            measureAfter tailWorkload "Status command push to usable replayed view" 30 back (fun _ ->
                push "/status\r"
                until "Status view" (fun () -> host.Value.FocusedRegion = Some "panel" && device.Contains "Status"))

            back ()
            push "中文 e\u0301 👩‍💻"
            until "Unicode draft" (fun () -> editor () |> Option.exists (fun (text, _) -> text = "中文 e\u0301 👩‍💻"))

            for width, height in [ 120, 40; 80, 24; 60, 40; 160, 16; 40, 12 ] do
                device.Resize(width, height)

                until "reflowed draft" (fun () -> device.Contains "中文 e\u0301 👩‍💻" && composerFrame width height)

                capture (sprintf "conversation-%dx%d" width height)

                assertThat
                    (editor () |> Option.exists (fun (text, _) -> text = "中文 e\u0301 👩‍💻"))
                    "Resize changed the draft"

            device.Resize(120, 40)
            push "\u0001/settings\r"
            visible "Interface"
            click "Interface"
            visible "Preview"
            capture "preferences-before"
            click "Color: Auto"
            visible "Color: Off"
            click "Symbols: Unicode"
            visible "Symbols: Simple"
            click "Apply preferences"
            visible "Applied for this client."
            until "simple borderless composer" (fun () -> composerFrame 120 40)
            capture "preferences-color-off-simple"
            push "\u001b"
            visible "Interface"
            push "\u001b"
            until "restored draft" (fun () -> editor () = Some("中文 e\u0301 👩‍💻", 0))
            capture "conversation-color-off-simple"

            let explicitColors =
                device.Read(fun screen ->
                    [ for y = 0 to screen.Height - 1 do
                          for x = 0 to screen.Width - 1 do
                              let style = screen[x, y].Style

                              if style.Foreground <> Default || style.Background <> Default then
                                  yield x, y ])

            assertThat explicitColors.IsEmpty "Color Off emitted explicit application colors"
            printfn "PASS live host: long history, stream, Unicode draft across five sizes, settings Apply, Color Off"

            File.WriteAllText(
                Path.Combine(output, "measurements.json"),
                JsonSerializer.Serialize(
                    {| measured_at = DateTimeOffset.UtcNow
                       build =
                        [ for assembly in
                              [ typeof<UiApp>.Assembly
                                typeof<ClientState>.Assembly
                                typeof<Request>.Assembly ] do
                              yield
                                  {| name = Path.GetFileName assembly.Location
                                     sha256 =
                                      File.ReadAllBytes assembly.Location
                                      |> SHA256.HashData
                                      |> Convert.ToHexStringLower |} ]
                       probe_sha256 =
                        File.ReadAllBytes(Path.Combine(__SOURCE_DIRECTORY__, "tui-acceptance.fsx"))
                        |> SHA256.HashData
                        |> Convert.ToHexStringLower
                       message_count = messageCount
                       source_utf8_bytes = sourceBytes
                       load_ms = loadMs
                       tail_utf8_bytes = Encoding.UTF8.GetByteCount tail
                       environment = Environment.OSVersion.ToString()
                       runtime = Environment.Version.ToString()
                       terminal = "TestTerminalDevice / VirtualTerminal; synthetic true-color dark background"
                       boundary =
                        "Input push or local protocol write to observed replay; includes polling up to 1ms. Allocations are process-wide, including fixture and preparation. No pixel latency or performance budget is claimed."
                       results = measurements |},
                    JsonSerializerOptions(WriteIndented = true)
                )
            )
        finally
            cancellation.Cancel()
            peer.Dispose()

            try
                waitUnit running
            with :? OperationCanceledException ->
                ()

            waitUnit server
    finally
        if File.Exists socketPath then
            File.Delete socketPath

run ()
printfn "Artifacts: %s" output
