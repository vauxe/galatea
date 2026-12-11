module Galatea.App.TerminalPtyTests

open System
open System.Diagnostics
open System.Collections.Concurrent
open System.IO
open System.Runtime.InteropServices
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.App
open Galatea.App.Common
open Galatea.App.TerminalTestFixture
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tests
open Galatea.Tui
open Galatea.App.Transport

let private isComposerRow (row: string) =
    row.StartsWith("❯ ", StringComparison.Ordinal)

/// Reconstruct PTY output; raw ANSI diffs do not contain complete visible lines.
type private PtyScreen() =
    let terminal = VirtualTerminal(90, 24)

    member _.Write(bytes: byte[], count: int) =
        terminal.Write(ReadOnlySpan(bytes, 0, count))

    member _.Resize(width, height) = terminal.Resize(width, height)
    member _.Contains(text: string) = terminal.Contains text
    member _.Clipboard = terminal.Clipboard
    member _.Rows = terminal.Text.Split('\n')

    member _.Cursor =
        if terminal.CursorVisible then
            Some terminal.Cursor
        else
            None

    member _.Cell(x, y) = TestCell.FromCell terminal[x, y]

// PTY reads can expose a partial frame; clicks need coordinates from a stable visible layout.
let private clickStableText (screen: PtyScreen) pump write button (label: string) =
    let timer = Stopwatch.StartNew()
    let mutable location = None
    let mutable stableSince = timer.Elapsed
    let mutable ready = false

    while not ready do
        if timer.Elapsed >= TimeSpan.FromSeconds 8. then
            failtestf "Unstable click target %s. Screen:\n%s" label (String.Join("\n", screen.Rows))

        pump ()
        let rows = screen.Rows

        let next =
            rows
            |> Array.tryFindIndex (fun line -> line.Contains(label, StringComparison.Ordinal))
            |> Option.map (fun row -> rows[row].IndexOf(label, StringComparison.Ordinal) + 1, row + 1)

        if next.IsNone || next <> location then
            stableSince <- timer.Elapsed

        location <- next
        ready <- next.IsSome && timer.Elapsed - stableSince >= TimeSpan.FromMilliseconds 100.

    let column, line = location.Value
    write (sprintf "\u001b[<%d;%d;%dM\u001b[<%d;%d;%dm" button column line button column line)

module private Linux =
    [<DllImport("libc", EntryPoint = "ioctl", SetLastError = true)>]
    extern int setControllingTerminal(int fd, nativeint request, nativeint argument)

    [<DllImport("libc", SetLastError = true)>]
    extern int execvp(nativeint executable, nativeint argv)

let private checkedCall name result =
    if result <> 0 then
        failwithf "%s failed: %d (errno %d)" name result (Marshal.GetLastPInvokeError())

let tryRunPtyExec (argv: string array) =
    match Array.toList argv with
    | "--pty-exec" :: program :: arguments ->
        if Linux.setControllingTerminal (0, 0x540En, 0n) <> 0 then
            let error = Marshal.GetLastPInvokeError()
            eprintfn "TIOCSCTTY failed (errno %d)" error
            Some 1
        else
            use command = new UnixPty.CStringVector(program :: arguments)
            Linux.execvp (command.First, command.Pointer) |> ignore
            let error = Marshal.GetLastPInvokeError()
            eprintfn "execvp %s failed (errno %d)" program error
            Some 1
    | _ -> None

let private setPtySize label descriptor width height =
    let mutable size = WindowSize(Rows = uint16 height, Columns = uint16 width)
    checkedCall label (Libc.ioctl (descriptor, 0x5414un, &size))

let private startPty assembly arguments repository agentDirectory (environmentOverrides: Map<string, string>) =
    let master, slave = UnixPty.openPty ()

    try
        setPtySize "TIOCSWINSZ" slave 90 24

        let environment =
            UnixPty.environment ()
            |> Map.add "GALATEA_HOME" agentDirectory
            |> Map.add "TERM" "xterm-256color"
            |> Map.foldBack (fun key value inherited -> Map.add key value inherited) environmentOverrides

        let command =
            UnixPty.testCommand ("--pty-exec" :: "dotnet" :: assembly :: arguments)

        let pid =
            UnixPty.spawn master slave [ 0..2 ] (Some repository) true command environment

        Libc.close slave |> ignore
        pid, master
    with _ ->
        Libc.close slave |> ignore
        Libc.close master |> ignore
        reraise ()

let private startClientWith =
    startPty (Path.Combine(AppContext.BaseDirectory, "Galatea.App.dll"))

let private startClient = startClientWith [ "attach" ]

[<NoEquality; NoComparison>]
type private PtyOutput =
    | CaptureBytes of MemoryStream * backgroundReply: string option
    | CaptureText of StringBuilder
    | ReplyPerChunk of backgroundReply: string

type private PtyDeadline =
    | BeforePump of TimeSpan
    | AfterPump of TimeSpan

type private PtyDriver(launch, output, writeMessage) =
    let screen = PtyScreen()
    let buffer = Array.zeroCreate<byte> 65536
    let descriptors = Array.zeroCreate<PollDescriptor> 1
    let pid, master = launch ()

    let mutable exitStatus = None
    let mutable cursorSearch = 0
    let mutable backgroundSearch = 0

    do descriptors[0] <- PollDescriptor(Descriptor = master, Events = 1s)

    let outputText () =
        match output with
        | CaptureBytes(bytes, _) -> Encoding.UTF8.GetString(bytes.ToArray())
        | CaptureText text -> text.ToString()
        | ReplyPerChunk _ -> ""

    let write (text: string) =
        let bytes = Encoding.UTF8.GetBytes text
        let written = Libc.writeBytes (master, bytes, unativeint bytes.Length)
        Expect.equal written (nativeint bytes.Length) writeMessage

    let replyToQuery (rendered: string) (query: string) offset reply =
        let found = rendered.IndexOf(query, offset, StringComparison.Ordinal)

        if found >= 0 then
            write reply
            found + query.Length
        else
            offset

    let replyToCapturedQueries backgroundReply =
        let rendered = outputText ()
        cursorSearch <- replyToQuery rendered "\u001b[6n" cursorSearch "\u001b[1;1R"

        backgroundReply
        |> Option.iter (fun reply -> backgroundSearch <- replyToQuery rendered "\u001b]11;?" backgroundSearch reply)

    member _.Screen = screen
    member _.BackgroundSearch = backgroundSearch
    member _.ExitStatus = exitStatus
    member _.OutputText() = outputText ()
    member _.Write(text) = write text

    member _.Tail() =
        let value = outputText ()
        value.Substring(max 0 (value.Length - 3000))

    member _.ReadScreen() =
        let ready = Libc.poll (descriptors, 20)

        if ready > 0 && descriptors[0].Returned &&& 1s <> 0s then
            let count = int (Libc.read (master, buffer, unativeint buffer.Length))

            if count > 0 then
                match output with
                | CaptureBytes(bytes, backgroundReply) ->
                    bytes.Write(buffer, 0, count)
                    screen.Write(buffer, count)
                    replyToCapturedQueries backgroundReply
                | CaptureText text ->
                    screen.Write(buffer, count)
                    text.Append(Encoding.UTF8.GetString(buffer, 0, count)) |> ignore
                    replyToCapturedQueries None
                | ReplyPerChunk backgroundReply ->
                    let raw = Encoding.UTF8.GetString(buffer, 0, count)
                    replyToQuery raw "\u001b[6n" 0 "\u001b[1;1R" |> ignore
                    replyToQuery raw "\u001b]11;?" 0 backgroundReply |> ignore
                    screen.Write(buffer, count)

    member _.PollChild() =
        if exitStatus.IsNone then
            let mutable status = 0

            if UnixPty.waitpid (pid, &status, 1) = pid then
                exitStatus <- Some status

        exitStatus

    member this.Pump(allowExit) =
        this.ReadScreen()

        match this.PollChild() with
        | Some status when not allowExit ->
            match output with
            | CaptureText _ -> failtestf "Spatial PTY exited with %d: %O" status (outputText ())
            | _ -> failtestf "client exited %O: %s" exitStatus (this.Tail())
        | _ -> ()

    member this.WaitFor(condition, deadline, timedOut) =
        let timer = Stopwatch.StartNew()

        while not (condition ()) do
            match deadline with
            | BeforePump limit ->
                if timer.Elapsed > limit then
                    timedOut ()

                this.Pump false
            | AfterPump limit ->
                this.Pump false

                if timer.Elapsed >= limit then
                    timedOut ()

    member this.PumpFor(duration) =
        let timer = Stopwatch.StartNew()

        while timer.Elapsed < duration do
            this.Pump false

    member _.Resize(width, height) =
        screen.Resize(width, height)
        setPtySize "resize PTY" master width height
        checkedCall "SIGWINCH" (UnixPty.kill (pid, 28))

    member _.Close() =
        if exitStatus.IsNone then
            UnixPty.kill (pid, 9) |> ignore
            let mutable status = 0
            UnixPty.waitpid (pid, &status, 0) |> ignore

        Libc.close master |> ignore

let private fieldAt (item: JsonElement) (path: string) =
    (Some item, path.Split '.')
    ||> Array.fold (fun value key ->
        value
        |> Option.bind (fun (parent: JsonElement) ->
            if parent.ValueKind <> JsonValueKind.Object then
                None
            else
                match parent.TryGetProperty key with
                | true, child -> Some child
                | _ -> None))

let private requireText item key =
    fieldAt item key
    |> Option.map (fun v -> v.GetString() |> nonNull)
    |> Option.defaultWith (fun () -> failtestf "Missing %s in %O" key item)

/// Keep socket requests pending until the PTY scenario supplies their responses.
type private PtyBackend(directory: string) =
    let claim =
        BackendDiscovery.claimSupervisor directory |> Result.defaultWith failtest

    let transport = SocketInput.create directory 4 ignore CancellationToken.None
    let requests = ConcurrentQueue<JsonElement>()
    let subscriptions = ConcurrentQueue<string option>()
    let errors = ConcurrentQueue<string>()
    let pending = ConcurrentDictionary<string, TaskCompletionSource<ServerFrame>>()
    let details = ConcurrentDictionary<string, SessionDetail>()
    let history = ConcurrentDictionary<string, string>()

    let handlers =
        {
            sessionSnapshot =
                fun _ target ->
                    subscriptions.Enqueue target

                    let detail =
                        target
                        |> Option.bind (fun key ->
                            match details.TryGetValue key with
                            | true, detail -> Some detail
                            | _ -> None)

                    target, detail
            groupSnapshot = fun _ -> failtest "unexpected Group subscription"
            request =
                fun request cancellation ->
                    match request with
                    | Request.GetSession(id, target) ->
                        match details.TryGetValue target with
                        | true, detail -> Task.FromResult(ServerFrame.Reply(id, HostReply.SessionDetail(detail)))
                        | _ ->
                            Task.FromResult(
                                ServerFrame.Problem
                                    {
                                        owner = ProblemOwner.Request id
                                        code = ProblemCode.NotFound
                                        text = "Session not found."
                                    }
                            )
                    | _ ->
                        let reply =
                            TaskCompletionSource<ServerFrame>(TaskCreationOptions.RunContinuationsAsynchronously)

                        let id = Request.id request

                        match request with
                        | Request.ReadHistory(_, read) -> history[id] <- read.session
                        | _ -> ()

                        Expect.isTrue (pending.TryAdd(id, reply)) "request IDs are unique"
                        use document = JsonDocument.Parse(ClientProtocol.encode request)
                        requests.Enqueue(document.RootElement.Clone())
                        reply.Task.WaitAsync cancellation
            failed = fun error -> errors.Enqueue(error.ToString())
            stop = ignore
            snapshots =
                fun () ->
                    [
                        ServerFrame.Event(
                            HostEvent.Host
                                {
                                    instance = "00112233445566778899aabbccddeeff"

                                }
                        )
                    ]
        }

    let running = transport.Run handlers

    member _.HistorySession id = history[id]
    member _.Requests = requests
    member _.Subscriptions = subscriptions

    member _.NextRequest(until, description) =
        until (fun () -> not requests.IsEmpty || not errors.IsEmpty) description

        match errors.TryDequeue() with
        | true, error -> failtestf "socket backend failed: %s" error
        | _ -> ()

        match requests.TryDequeue() with
        | true, request -> request
        | _ -> failtest "socket backend ended without request"

    member _.Emit(packet: string) =
        let notification =
            ClientProtocol.readFrame ClientLimits.maxObjectUtf8Bytes packet
            |> Result.defaultWith (fun error -> failtest error.text)

        match notification with
        | ServerFrame.Event(HostEvent.Session detail) -> details[detail.session] <- detail
        | _ -> ()

        match Response.requestId notification with
        | Some id ->
            match pending.TryRemove id with
            | true, reply -> reply.SetResult notification
            | _ -> failtestf "No socket request awaits response: %s" packet
        | None -> transport.Publish notification

        Task.CompletedTask

    member this.FinishHistoryReads() =
        task {
            let mutable draining = true

            while draining do
                match requests.TryDequeue() with
                | true, request ->
                    Expect.equal
                        (requireText request "op")
                        "session.history"
                        "exit only leaves background history reads"

                    do!
                        ServerFrame.Reply(
                            requireText request "id",
                            HostReply.History(
                                requireText request "args.session",
                                HistoryResponseFixtures.page [] [] None
                            )
                        )
                        |> Protocol.encode
                        |> this.Emit

                | _ -> draining <- false

            return ()
        }

    interface IAsyncDisposable with
        member _.DisposeAsync() =
            ValueTask(
                task {
                    try
                        do! transport.Complete()
                        let! result = running
                        result |> Result.defaultWith failtest
                    finally
                        (transport :> IDisposable).Dispose()
                        claim.Dispose()
                }
                :> Task
            )

let private awaitSocketClientExit (backend: PtyBackend) (pty: PtyDriver) =
    task {
        let timer = Stopwatch.StartNew()

        while pty.ExitStatus.IsNone && timer.Elapsed < TimeSpan.FromSeconds 8. do
            do! backend.FinishHistoryReads()
            pty.Pump true
    }

let private run setupOnly () =
    task {
        let data = TestPaths.temporaryPath "galatea-tui-pty-"

        // Keep first-launch Status geometry independent of the checkout path and branch name.
        let repository =
            if setupOnly then
                data
            else
                Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "../.."))

        let agent = Path.Combine(data, "galatea")
        Directory.CreateDirectory agent |> ignore
        let mutable driver: PtyDriver option = None

        try
            use backend = new PtyBackend(agent)
            let launch = if setupOnly then startClientWith [] else startClient
            // This journey exercises offline starter metadata and uses a synthetic API key.
            let offlineDiscovery =
                Map.ofList
                    [
                        "https_proxy", "http://127.0.0.1:1"
                        "HTTPS_PROXY", "http://127.0.0.1:1"
                        "no_proxy", "localhost,127.0.0.1"
                        "NO_PROXY", "localhost,127.0.0.1"
                    ]

            use output = new MemoryStream()

            let pty =
                PtyDriver(
                    (fun () -> launch repository agent offlineDiscovery),
                    CaptureBytes(output, Some "\u001b]11;rgb:fafa/f8f8/f5f5\u001b\\"),
                    "PTY accepted input"
                )

            driver <- Some pty
            let requests = backend.Requests
            let screen = pty.Screen
            let write = pty.Write
            let pump = pty.Pump
            let tail = pty.Tail

            let until condition description =
                pty.WaitFor(
                    condition,
                    BeforePump(TimeSpan.FromSeconds 8.),
                    fun () ->
                        failtestf
                            "timeout: %s (%d PTY bytes, %d pending requests). Screen:\n%s"
                            description
                            output.Length
                            requests.Count
                            (String.Join("\n", screen.Rows))
                )

            let clickTextButton label =
                clickStableText screen (fun () -> pump false) write 0 label

            let nextRequest () = backend.NextRequest(until, "request")

            let emit packet = task { return! backend.Emit packet }

            let nextWorkRequest =
                let rec nextWorkRequest () =
                    task {
                        let request = nextRequest ()

                        match requireText request "op" with
                        | "settings" ->
                            do!
                                emit (
                                    Protocol.encode (
                                        ServerFrame.Reply(
                                            requireText request "id",
                                            HostReply.Settings(SettingsFixtures.unconfigured)
                                        )
                                    )
                                )

                            return! nextWorkRequest ()
                        | "session.history" ->
                            do!
                                ServerFrame.Reply(
                                    requireText request "id",
                                    HostReply.History(
                                        requireText request "args.session",
                                        HistoryResponseFixtures.page [] [] None
                                    )
                                )
                                |> Protocol.encode
                                |> emit

                            return! nextWorkRequest ()
                        | _ -> return request
                    }

                nextWorkRequest

            until (fun () -> screen.Contains "❯ " && screen.Contains "? keys") "initial render"

            until
                (fun () ->
                    let rows = screen.Rows

                    let composerY =
                        rows |> Array.findIndexBack (fun row -> row.TrimStart().StartsWith("❯ "))

                    pty.BackgroundSearch > 0
                    && rows[23].Contains "? keys"
                    && rows[23].Contains "─"
                    && not (String.IsNullOrWhiteSpace rows[composerY - 1])
                    && rows[composerY + 1].Contains "? keys")
                "reported light background and stable idle footer"

            let initialRows = screen.Rows
            let initialFooter = initialRows[23]

            let directoryName =
                Path.GetFileName(repository.TrimEnd(Path.DirectorySeparatorChar))
                |> ClientChrome.abbreviate 18

            Expect.isGreaterThan pty.BackgroundSearch 0 "the real console adapter queried its host background"
            Expect.isFalse (screen.Contains "New session") "the draft has no placeholder session title"
            Expect.isFalse (initialFooter.Contains "Idle") "PTY supporting footer omits routine state"
            Expect.stringContains initialFooter directoryName "PTY supporting footer identifies the working directory"
            Expect.isFalse (initialFooter.Contains "Shared") "PTY supporting footer omits internal host launch mode"
            let footerX = initialFooter.IndexOf(directoryName, StringComparison.Ordinal)

            Expect.equal
                (screen.Cell(footerX, 23)).Background
                (Nullable())
                "supporting footer leaves the host background visible in Auto mode"

            Expect.isFalse (screen.Contains "Describe what you want to do.") "PTY startup has no introduction"
            Expect.isFalse (initialRows[0].Contains "New conversation") "row zero has no draft ribbon"
            Expect.stringContains initialFooter "auto" "the idle footer shows the permission mode"

            Expect.equal (screen.Cell(0, 0)).Background (Nullable()) "empty space leaves background to the host"
            Expect.isFalse (screen.Contains "/sessions to resume") "PTY startup omits the old history hint"

            let composerY =
                initialRows |> Array.findIndexBack (fun row -> row.TrimStart().StartsWith("❯ "))

            let initialHorizon = initialRows[composerY - 1]
            Expect.isFalse (initialHorizon.Contains "Idle") "PTY idle horizon omits routine state"
            Expect.equal composerY 22 "borderless editor sits directly above the supporting footer"
            Expect.isTrue (initialRows[composerY - 1].StartsWith("─")) "PTY horizon draws a full-width rule"
            Expect.isFalse (initialRows |> Array.exists isComposerBorder) "input has no enclosing border"
            Expect.stringContains initialRows[23] "? keys" "idle footer advertises command discovery"
            Expect.isTrue (initialRows[23].Contains "─") "datum closes on the final row"

            if setupOnly then
                File.WriteAllText(Path.Combine(agent, "config.json"), "{}")

                let settings =
                    ClientSettings.State(agent, Config.load agent |> Result.defaultWith failtest)

                let initial = settings.Get(None, []) |> Result.defaultWith failtest

                let first = nextRequest ()
                Expect.equal (requireText first "op") "settings" "first launch reads host metadata"

                do!
                    ServerFrame.Reply(requireText first "id", HostReply.Settings(initial))
                    |> Protocol.encode
                    |> emit

                until (fun () -> screen.Contains "Download 8 companions") "first launch opens setup"
                write "\u001b"

                until
                    (fun () -> screen.Contains "No model configured. …standing by.")
                    "Escape returns to the unconfigured landing"

                write "/setup\r"
                until (fun () -> screen.Contains "Download 8 companions") "slash command reopens setup"

                write "\t\r"
                until (fun () -> screen.Contains "STARTER PRESETS") "provider list"
                write "\u001b[F"

                until
                    (fun () ->
                        screen.Contains "❯ OpenAI-Compatible"
                        && screen.Contains "https://example.com/v1"
                        && screen.Contains "Continue")
                    "last starter row and custom endpoint fit the 24-row wizard"

                write "\u001b[H"
                until (fun () -> screen.Contains "❯ Anthropic") "return to first starter row"
                write "\u001b[1;3D"
                until (fun () -> screen.Contains "Download 8 companions") "Alt+Left returns from the provider list"
                write "\t\r"
                until (fun () -> screen.Contains "STARTER PRESETS") "provider step after returning to the roster"
                write "\u0003"

                until
                    (fun () -> screen.Contains "No model configured. …standing by.")
                    "Ctrl+C exits directly from provider"

                write "/setup\r"
                until (fun () -> screen.Contains "Download 8 companions") "reopen setup after direct exit"
                write "\t\r"
                until (fun () -> screen.Contains "❯ Anthropic") "first starter row"
                write (String.replicate 7 "\u001b[B")
                until (fun () -> screen.Contains "❯ OpenAI  ") "select OpenAI"
                write "\r"
                until (fun () -> screen.Contains "Hidden input") "new credential opens masked paste"
                let key = "pty-fixture-key"
                let paste = "\u001b[200~" + key + "\u001b[201~"
                write paste
                until (fun () -> screen.Contains(String.replicate key.Length "•")) "pasted key is masked"
                Expect.isFalse (screen.Contains key) "key stays off screen"
                write "\r"

                until
                    (fun () -> screen.Contains "recommended" && screen.Contains "gpt-6.2-astra")
                    "public starter model"

                write "\u001b"

                until (fun () -> screen.Contains "Paste API key") "Escape from the model editor restores credentials"

                write "\u001b"
                until (fun () -> screen.Contains "❯ OpenAI  ") "Escape restores the selected provider"
                write "\r"
                until (fun () -> screen.Contains "Paste API key") "re-enter credentials"
                write (paste + "\r")
                until (fun () -> screen.Contains "Reasoning ‹ medium ›") "real default effort on re-entry"
                write "\t\u001b[C"
                until (fun () -> screen.Contains "Reasoning ‹ high ›") "Right steps the focused effort"
                write " "
                until (fun () -> screen.Contains "Reasoning ‹ xhigh ›") "Space cycles effort"
                write "\u001b[D"
                until (fun () -> screen.Contains "Reasoning ‹ high ›") "Left returns to high"
                write "\r"
                until (fun () -> screen.Contains "Reasoning ‹ xhigh ›") "Enter cycles the focused effort"
                write "\u0013"
                let save = nextRequest ()

                let saved =
                    match Protocol.decode ClientLimits.maxObjectUtf8Bytes (save.GetRawText()) with
                    | Ok(Request.Settings(_, SettingsRequest.Update(version, sections))) ->
                        Expect.equal
                            (List.map ConfigurationSection.key sections)
                            [ "providers"; "model" ]
                            "atomic provider and model write"

                        settings.Update(version, sections, [])
                        |> Result.mapError _.text
                        |> Result.defaultWith failtest
                    | other -> failtestf "Expected versioned setup save: %O" other

                let provider = saved.config.providers.Value["openai"]
                Expect.equal saved.config.model.Value.reasoning_effort (Some "xhigh") "wizard saves the selected effort"
                Expect.isNone provider.key_env "setup selects the local key"
                let path = provider.key_file.Value
                Expect.equal (Path.GetDirectoryName path) (Path.Combine(agent, "keys")) "private key directory"
                Expect.equal (ApiKeyStore.read path) (Ok key) "saved file holds the pasted key"
                Expect.isFalse (save.GetRawText().Contains key) "wire request only carries the path"

                do!
                    ServerFrame.Reply(requireText save "id", HostReply.Settings(saved))
                    |> Protocol.encode
                    |> emit

                until
                    (fun () ->
                        screen.Contains "What can you tell me about this workspace?"
                        && screen.Contains "gpt-6.2-astra")
                    "ready-to-chat canvas"

                write "/context\r"
                until (fun () -> screen.Contains "Send a message to inspect context usage.") "pre-turn context"
                write "\u001b[B\u001b[6~\u001b"

                until
                    (fun () -> not (screen.Contains "Send a message to inspect context usage."))
                    "read-only context dismisses"

                write "/status\r"
                let status = nextRequest ()
                Expect.equal (requireText status "op") "host.status" "independent Status request"

                do!
                    ServerFrame.Reply(requireText status "id", HostReply.HostStatus(QueryResponseFixtures.hostStatus))
                    |> Protocol.encode
                    |> emit

                until (fun () -> screen.Contains "Database" && screen.Contains "Uptime") "read-only status"
                let before = screen.Rows
                let top = before |> Array.findIndex (fun row -> row.Contains "◇ Status")
                write "\u001b[6~"
                until (fun () -> screen.Rows[top + 1] <> before[top + 1]) "read-only status PageDown"
                Expect.equal screen.Rows[top] before[top] "scrolling keeps the top rule pinned"
                write "\u001b[5~"
                until (fun () -> screen.Rows[top + 1] = before[top + 1]) "read-only status PageUp"
                write "\u001b"
                until (fun () -> not (screen.Contains "◇ Status")) "read-only status Esc"
                write "\u0004"
            else
                write "hello\r"
                let! first = nextWorkRequest ()
                Expect.equal (requireText first "op") "session.message" "first submission"
                Expect.equal (requireText first "args.text") "hello" "first message text"
                let selected = requireText first "args.target.selector"
                let session = SessionTarget.ofSelector selected
                Expect.contains backend.Subscriptions (Some selected) "the draft subscribes before first submission"

                do!
                    emit (
                        Protocol.encode (
                            ServerFrame.Reply(
                                requireText first "id",
                                HostReply.Accepted(AdmissionKind.Message, session, "i", 1L)
                            )
                        )
                    )

                let snapshot = QueryResponseFixtures.snapshot session

                do!
                    emit (
                        Protocol.encode (
                            ServerFrame.Event(
                                HostEvent.Session
                                    { snapshot with
                                        instance = "00112233445566778899aabbccddeeff"
                                        selector = selected
                                        title = Some "Fix login"
                                        state = SessionRunState.Running
                                        head = Some "i"
                                        stepping = true
                                        binding = { snapshot.binding with model = "fake" }
                                        workspace = WorkspaceSnapshot.Dir(repository, SnapshotAccess.ReadWrite)
                                        context =
                                            {
                                                estimated_tokens = Some 10L
                                                window_tokens = 1000L
                                            }
                                    }
                            )
                        )
                    )


                let initialHistory = nextRequest ()

                Expect.equal
                    (requireText initialHistory "op")
                    "session.history"
                    "the Session head starts a history read"

                Expect.contains
                    backend.Subscriptions
                    (Some session)
                    "the admitted Session subscribes before its history read"

                do!
                    ServerFrame.Reply(
                        requireText initialHistory "id",
                        HostReply.History(session, HistoryResponseFixtures.page [] [] None)
                    )
                    |> Protocol.encode
                    |> emit

                let draft = "中文草稿\nsecond line"
                write ("\u001b[200~" + draft + "\u001b[201~")

                let streamed =
                    String.concat "\n" [ for n in 1..50 -> $"line-{n}" ] + "\nstream-visible"

                do!
                    ServerFrame.Event(HostEvent.Delta(session, Some "turn", false, streamed))
                    |> Protocol.encode
                    |> emit

                until (fun () -> screen.Contains "stream-visible") "stream while editing"
                let activeRows = screen.Rows

                let activeComposerY = activeRows |> Array.findIndexBack isComposerRow

                Expect.isFalse (screen.Contains "Describe what you want to do.") "conversation contains no introduction"

                let activeHorizon = activeRows[activeComposerY - 1]

                Expect.stringContains activeHorizon "Fix login" "the actual Session title appears in the horizon"
                Expect.stringContains activeHorizon "fake" "wide horizon keeps the configured model"
                Expect.isFalse (activeHorizon.Contains "working") "routine work state stays out of horizon"
                Expect.isFalse (screen.Contains "Waiting for model") "assistant text removes the waiting row"
                Expect.stringStarts activeRows[activeComposerY] "❯ " "streaming does not change the input prompt"

                Expect.stringContains
                    activeRows[23]
                    "No model configured · Enter or /setup"
                    "the notice takes priority over key hints"

                clickTextButton "Details"
                until (fun () -> screen.Contains "Hide notice") "notice details"
                clickTextButton "Hide notice"

                until (fun () -> not (screen.Rows[23].Contains "No model configured · Enter or /setup")) "notice hidden"

                write "\u001b"
                until (fun () -> screen.Rows[23].Contains "interrupt") "active execution controls"
                Expect.stringContains screen.Rows[23] "interrupt" "active execution has contextual controls"
                Expect.isTrue (screen.Rows[23].Contains "─") "active datum closes on the final row"
                Expect.isGreaterThan activeComposerY 17 "accepted message keeps editor at bottom"
                Expect.isFalse (activeRows |> Array.exists isComposerBorder) "active editor remains borderless"

                Expect.isFalse (screen.Rows[0].Contains "Fix login") "row zero remains free of permanent chrome"

                write "\u001b[<64;5;5MX"

                until
                    (fun () -> screen.Contains "second lineX" && not (screen.Contains "stream-visible"))
                    "wheel up scrolls history while typing continues"

                write ("\u007f" + String.replicate 5 "\u001b[<65;5;5M" + "Y")

                until
                    (fun () -> screen.Contains "second lineY" && screen.Contains "stream-visible")
                    "wheel down returns to the reply while typing continues"

                write "\u007f"

                Expect.isFalse
                    (requests.ToArray()
                     |> Array.exists (fun request -> requireText request "op" = "session.message"))
                    "pasted newline did not submit a message"

                do! emit (Protocol.encode (HistoryResponseFixtures.reply session "turn" 3L "committed-answer"))
                until (fun () -> screen.Contains "committed-answer") "committed reply"
                pty.Resize(40, 18)
                let mutable narrowRows = [||]

                until
                    (fun () ->
                        let rows = screen.Rows

                        let composerY = rows |> Array.tryFindIndexBack (isComposerRow)

                        let ready =
                            rows.Length >= 18
                            && rows[17].Contains "Enter queue"
                            && (composerY |> Option.exists (fun y -> y > 0 && rows[y - 1].Contains "fake"))
                            && not (rows |> Array.exists isComposerBorder)

                        if ready then
                            narrowRows <- rows

                        ready)
                    "narrow status"

                let narrowComposerY = narrowRows |> Array.findIndexBack (isComposerRow)

                let narrowHorizonY = narrowComposerY - 1
                let narrowStatus = narrowRows[narrowHorizonY]
                Expect.isFalse (narrowStatus.Contains "New session") "PTY narrow view has no placeholder heading"
                Expect.isFalse (narrowStatus.Contains "working") "PTY narrow status omits routine execution state"

                Expect.isFalse
                    (narrowStatus.Contains "Fix login")
                    "narrow horizon drops low-priority title before model and context"

                Expect.isFalse (narrowStatus.Contains "Shared") "narrow horizon omits internal host launch mode"
                Expect.stringContains narrowStatus "fake" "narrow status leaves group for the configured model"

                Expect.isTrue
                    (narrowRows[narrowComposerY + 1].Contains "second line")
                    "PTY narrow multiline editor remains above the composer gap"

                Expect.stringContains
                    narrowRows[narrowComposerY + 2]
                    "Enter queue"
                    "supporting status follows the editor"

                Expect.isTrue (narrowRows[17].Contains "─") "narrow datum closes the composer"
                write "\r"
                let! submitted = nextWorkRequest ()
                Expect.equal (requireText submitted "args.text") draft "multiline paste survives output and resize"
                Expect.equal (requireText submitted "args.target.id") session "follow-up uses admitted Session ID"

                do!
                    emit (
                        Protocol.encode (
                            ServerFrame.Reply(
                                requireText submitted "id",
                                HostReply.Accepted(AdmissionKind.Message, session, "followup-input", 4L)
                            )
                        )
                    )

                let expected = "abcdefghijklmnopqrstuvwxyz0123456789"

                for index, character in expected |> Seq.indexed do
                    write (string character)

                    do!
                        ServerFrame.Event(HostEvent.Delta(session, Some "turn2", false, $"background-{index}"))
                        |> Protocol.encode
                        |> emit

                    pump false

                until
                    (fun () ->
                        screen.Rows
                        |> Array.map _.Trim()
                        |> String.concat ""
                        |> fun text -> text.Contains "background-35")
                    "concurrent replies"

                write "\r"
                let! typed = nextWorkRequest ()
                Expect.equal (requireText typed "args.text") expected "no input lost while output enters scrollback"

                do!
                    emit (
                        Protocol.encode (
                            ServerFrame.Reply(
                                requireText typed "id",
                                HostReply.Accepted(AdmissionKind.Message, session, "typed-input", 5L)
                            )
                        )
                    )

                write "\u001b"
                let! interrupted = nextWorkRequest ()
                Expect.equal (requireText interrupted "op") "session.control" "Escape stops active work"
                Expect.equal (requireText interrupted "args.kind") "cancel" "Escape requests Session cancellation"
                Expect.equal (requireText interrupted "args.session") session "Escape targets the current Session"

                do!
                    emit (
                        Protocol.encode (
                            ServerFrame.Reply(
                                requireText interrupted "id",
                                HostReply.Accepted(AdmissionKind.Control, session, "escape-stop", 6L)
                            )
                        )
                    )


                let shortWait () =
                    pty.PumpFor(TimeSpan.FromMilliseconds 150.)

                // Let the client record the Escape cancellation receipt before the next cancel.
                shortWait ()
                write "\u0003"
                let! cancelled = nextWorkRequest ()

                Expect.equal
                    (requireText cancelled "op")
                    "session.control"
                    "Ctrl+C sends a control while work is active"

                Expect.equal (requireText cancelled "args.kind") "cancel" "Ctrl+C cancels"
                Expect.equal (requireText cancelled "args.session") session "cancel targets the admitted Session ID"

                do!
                    emit (
                        Protocol.encode (
                            ServerFrame.Reply(
                                requireText cancelled "id",
                                HostReply.Accepted(AdmissionKind.Control, session, "cancel-input", 6L)
                            )
                        )
                    )

                write "\u0010new session\r"
                shortWait ()
                write "first draft\r"
                let! refused = nextWorkRequest ()
                Expect.equal (requireText refused "op") "session.message" "new conversation first admission"

                Expect.isFalse
                    (requireText refused "args.target.selector" = selected)
                    "new conversation has a fresh selector"

                write "second draft\r"
                shortWait ()
                Expect.isTrue requests.IsEmpty "message waits for the creation receipt"

                do!
                    ServerFrame.Problem
                        {
                            owner = ProblemOwner.Request(requireText refused "id")
                            code = ProblemCode.Refused
                            text = "creation refused"
                        }
                    |> Protocol.encode
                    |> emit

                until (fun () -> screen.Contains "creation ref") "creation refusal notice"
                clickTextButton "Details"
                until (fun () -> screen.Contains "creation refused") "full creation refusal in Details"
                write "\u001b"
                shortWait ()
                write "\r"
                let! secondRetry = nextWorkRequest ()

                let retrySession =
                    SessionTarget.ofSelector (requireText secondRetry "args.target.selector")

                Expect.equal
                    (requireText secondRetry "args.text")
                    "second draft"
                    "newer queued message remains its own draft"

                Expect.equal
                    (requireText secondRetry "args.target.setup.workdir")
                    repository
                    "rejected selector retains its directory"

                write "\u0010warnings\r"

                until
                    (fun () -> screen.Contains "Restore to empty composer" && screen.Contains "first draft")
                    "separate recovered first draft"

                clickTextButton "Restore to empty composer"
                until (fun () -> screen.Contains "Recovered message restored") "first message restored separately"
                write "\u0003"

                until
                    (fun () ->
                        let rows = screen.Rows
                        rows[rows.Length - 2].Contains "first draft")
                    "restored first draft in composer"

                write "\r"
                shortWait ()
                Expect.isTrue requests.IsEmpty "restored first draft waits behind the new creation observation"
                write "\u0004"
                // The admitted Session still runs, so leaving first asks whether to keep that work.
                until (fun () -> screen.Contains "Leave running") "leave prompt for running work"

                until (fun () -> screen.Contains "Background tasks are running.") "the prompt explains what is running"

                Expect.isTrue (screen.Contains "Stop tasks & exit") "the second choice explains that work stops"
                write "\r"
                shortWait ()
                Expect.isNone pty.ExitStatus "the client waits for both message admissions before exiting"

                do!
                    emit (
                        Protocol.encode (
                            ServerFrame.Reply(
                                requireText secondRetry "id",
                                HostReply.Accepted(AdmissionKind.Message, retrySession, "retry-input", 3L)
                            )
                        )
                    )

                let! firstRetry = nextWorkRequest ()

                Expect.equal
                    (requireText firstRetry "args.text")
                    "first draft"
                    "recovered message sends as a distinct request"

                Expect.equal
                    (requireText firstRetry "args.target.id")
                    retrySession
                    "recovered request follows admitted Session"

                do!
                    emit (
                        Protocol.encode (
                            ServerFrame.Reply(
                                requireText firstRetry "id",
                                HostReply.Accepted(AdmissionKind.Message, retrySession, "recovered-input", 4L)
                            )
                        )
                    )

            do! awaitSocketClientExit backend pty
            Expect.isSome pty.ExitStatus ("Ctrl+D exits the empty composer: " + tail ())
            Expect.equal pty.ExitStatus (Some 0) ("client exits cleanly: " + tail ())
            return Expect.isTrue (pty.OutputText().Contains("\u001b[?1049h")) "client enters the full-screen buffer"
        finally
            driver |> Option.iter (fun pty -> pty.Close())

            if Directory.Exists data then
                Directory.Delete(data, true)
    }

let private runKeyboardWorkflow remoteClipboard () =
    task {

        let data = TestPaths.temporaryPath "galatea-pty-workflow-"

        let agent = Path.Combine(data, "galatea")
        let workspace = Path.Combine(data, "workspace")
        let clipboard = Path.Combine(data, "clipboard.txt")
        let helperDirectory = Path.Combine(data, "bin")
        Directory.CreateDirectory agent |> ignore
        Directory.CreateDirectory workspace |> ignore
        Directory.CreateDirectory helperDirectory |> ignore
        let referenceFile = Path.Combine(workspace, "note.txt")
        File.WriteAllText(referenceFile, "workspace reference")
        let clipboardHelper = Path.Combine(helperDirectory, "wl-copy")
        File.WriteAllText(clipboardHelper, "#!/bin/sh\ncat > \"$GALATEA_TEST_CLIPBOARD\"\n")

        File.SetUnixFileMode(
            clipboardHelper,
            UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
        )

        let inheritedPath =
            Environment.GetEnvironmentVariable "PATH"
            |> Option.ofObj
            |> Option.defaultValue "/usr/bin:/bin"

        let environment =
            Map.ofList
                [
                    "PATH", helperDirectory + ":" + inheritedPath
                    "WSL_DISTRO_NAME", ""
                    "WSL_INTEROP", ""
                    "WAYLAND_DISPLAY", "galatea-test"
                    "DISPLAY", ""
                    "SSH_TTY", (if remoteClipboard then "/dev/pts/test" else "")
                    "SSH_CONNECTION", ""
                    "SSH_CLIENT", ""
                    "MOSH_IP", ""
                    "TERM_PROGRAM", ""
                    "TMUX", ""
                    "STY", ""
                    "GALATEA_TEST_CLIPBOARD", clipboard
                ]

        let mutable driver: PtyDriver option = None

        try
            use backend = new PtyBackend(agent)
            use output = new MemoryStream()

            let pty =
                PtyDriver(
                    (fun () -> startClient workspace agent environment),
                    CaptureBytes(output, None),
                    "PTY accepted keyboard input"
                )

            driver <- Some pty
            let requests = backend.Requests
            let screen = pty.Screen
            let write = pty.Write
            let pump = pty.Pump
            let tail = pty.Tail

            let timedOut description =
                failtestf
                    "timeout: %s. Received %d bytes, %d requests. Last output: %O. Screen:\n%s"
                    description
                    output.Length
                    requests.Count
                    (tail ())
                    (String.Join("\n", screen.Rows))

            let until condition description =
                pty.WaitFor(condition, BeforePump(TimeSpan.FromSeconds 8.), fun () -> timedOut description)

            let untilStable condition duration description =
                let timer = Stopwatch.StartNew()
                let mutable stableSince = None

                while stableSince
                      |> Option.exists (fun since -> timer.Elapsed - since >= duration)
                      |> not do
                    if timer.Elapsed > TimeSpan.FromSeconds 8. then
                        timedOut description

                    if condition () then
                        if stableSince.IsNone then
                            stableSince <- Some timer.Elapsed
                    else
                        stableSince <- None

                    pump false

            let clickTextButton button label =
                clickStableText screen (fun () -> pump false) write button label

            let settle () =
                pty.PumpFor(TimeSpan.FromMilliseconds 250.)

            let nextRequest description =
                backend.NextRequest(until, description + " protocol request")

            let emit packet = task { return! backend.Emit packet }

            let send notification = Protocol.encode notification |> emit

            let respond kind id json =
                task {
                    use document = JsonDocument.Parse(json: string)

                    let notification =
                        if kind = "history" then
                            HistoryResponseFixtures.notification (backend.HistorySession id) (id, document.RootElement)
                        else
                            QueryResponseFixtures.notification (kind, id, document.RootElement)

                    return! send notification
                }

            let settings =
                SettingsFixtures.json
                    """{"version":"v1","saved":{"kind":"openai","model":"fake"},"provider_models":{"openai":["fake","custom-model"]}}"""

            let mutable sessionsResponse = ""

            let text path request =
                fieldAt request path
                |> Option.bind (fun value ->
                    if value.ValueKind = JsonValueKind.String then
                        Option.ofObj (value.GetString())
                    else
                        None)
                |> Option.defaultValue ""

            let expectRequest =
                let rec expectRequest description matches =
                    task {
                        let request = nextRequest description

                        if matches request then
                            return request
                        else
                            match text "op" request with
                            | "settings" when text "args.kind" request = "get" ->
                                do! respond "settings" (text "id" request) settings
                                return! expectRequest description matches
                            | "session.history" ->
                                do! respond "history" (text "id" request) """{"messages":[],"tasks":[]}"""
                                return! expectRequest description matches
                            | "session.list" when sessionsResponse <> "" ->
                                do! respond "sessions" (text "id" request) sessionsResponse
                                return! expectRequest description matches
                            | "group" when text "args.kind" request = "list" ->
                                do!
                                    send (
                                        ServerFrame.Reply(
                                            text "id" request,
                                            HostReply.Group(GroupReply.Listed([], None))
                                        )
                                    )

                                return! expectRequest description matches
                            | _ ->
                                return
                                    failtestf
                                        "Expected %s, got %s. PTY: %s"
                                        description
                                        (request.GetRawText())
                                        (tail ())
                    }

                expectRequest

            let discoverModels () =
                task {
                    let! request =
                        expectRequest "OpenAI discovery" (fun request ->
                            text "op" request = "settings"
                            && text "args.kind" request = "available_models"
                            && text "args.provider" request = "openai")

                    let models =
                        [
                            for slug in [ "fake"; "custom-model" ] ->
                                {
                                    slug = slug
                                    display_name = "Gateway " + slug
                                    reasoning_levels = None
                                    context_window = None
                                    default_reasoning_level = None
                                }
                        ]

                    do!
                        send (
                            ServerFrame.Reply(
                                text "id" request,
                                HostReply.AvailableModels(
                                    {
                                        provider = Some "openai"
                                        models = models
                                    }
                                )
                            )
                        )
                }

            until (fun () -> screen.Contains "/ commands" && screen.Contains "? keys") "initial render"
            let startupRows = screen.Rows

            let startupComposerY =
                startupRows |> Array.findIndex (fun row -> row.StartsWith("❯ "))

            Expect.isTrue
                (startupRows[startupComposerY - 1].StartsWith("─"))
                "unknown PTY background keeps horizon rule"

            Expect.equal (startupComposerY + 1) 23 "supporting status follows input directly"
            Expect.stringContains startupRows[23] "? keys" "PTY idle footer keeps command discovery"
            Expect.isTrue (startupRows[23].Contains "─") "PTY idle datum closes on the final row"

            let! startupSettings =
                expectRequest "startup settings" (fun request -> text "op" request = "settings")

            do! respond "settings" (text "id" startupSettings) settings
            write "/new session\r"
            settle ()
            write "\u001bp"

            let! modelQuery =
                expectRequest "model settings" (fun request ->
                    text "op" request = "settings"
                    && text "args.kind" request = "get"
                    && not (fst ((TestJson.payload request).TryGetProperty "workdir")))

            until (fun () -> screen.Contains "Select model") "model picker loading"
            do! respond "settings" (text "id" modelQuery) settings
            do! discoverModels ()
            until (fun () -> screen.Contains "Gateway fake · fake · ✓") "active discovered model marked"
            until (fun () -> screen.Contains "Gateway custom-model · custom-model") "gateway catalog loaded"
            write "\u001b[B\r"
            until (fun () -> not (screen.Contains "Select model")) "Enter applies the selected Session model"

            let! save =
                expectRequest "model defaults save" (fun request ->
                    text "op" request = "settings" && text "args.kind" request = "update")

            Expect.equal (text "args.expected_version" save) "v1" "Enter saves using the loaded version"

            Expect.equal
                ((TestJson.payload save).GetProperty("sections").EnumerateArray()
                 |> Seq.pick (fun section ->
                     fieldAt section "model_dto.model"
                     |> Option.map (fun model -> model.GetString() |> nonNull)))
                "custom-model"
                "the selected model becomes the default"

            do! respond "settings" (text "id" save) settings
            settle ()
            // `@` completion lists the launch directory locally; Enter inserts the path as text.
            write "@note"
            until (fun () -> screen.Contains "note.txt") "local reference candidate"
            settle ()
            write "\r"
            until (fun () -> screen.Contains "@note.txt") "reference inserted into the draft"
            settle ()
            write "\u001bv"
            settle ()
            write "review this note\r"

            let! first =
                expectRequest "first message" (fun request -> text "op" request = "session.message")

            Expect.equal
                (text "args.text" first)
                "@note.txt review this note"
                "Alt+V leaves the reference draft intact with no avatar"

            Expect.equal (text "args.target.setup.model" first) "custom-model" "chosen model applies to first message"

            Expect.equal
                (text "args.target.setup.workdir" first)
                workspace
                "the launch directory applies to the first message"

            let selector = text "args.target.selector" first
            let workflowSession = SessionTarget.ofSelector selector

            do!
                send (
                    ServerFrame.Reply(
                        text "id" first,
                        HostReply.Accepted(AdmissionKind.Message, workflowSession, "first-input", 1L)
                    )
                )

            let snapshot =
                { QueryResponseFixtures.snapshot workflowSession with
                    selector = selector
                    binding.model = "custom-model"
                    workspace = WorkspaceSnapshot.Dir(workspace, SnapshotAccess.ReadWrite)
                    instance = "00112233445566778899aabbccddeeff"
                    context.window_tokens = 10000L
                }

            do!
                send (
                    ServerFrame.Event(
                        HostEvent.Session
                            { snapshot with
                                head = Some "first-input"
                            }
                    )
                )

            let! initialHistory =
                expectRequest "initial conversation history" (fun request -> text "op" request = "session.history")

            Expect.contains
                backend.Subscriptions
                (Some workflowSession)
                "the admitted Session subscribes before history"

            do! respond "history" (text "id" initialHistory) """{"messages":[],"tasks":[]}"""

            do! send (HistoryResponseFixtures.reply workflowSession "reply-call" 2L "reply selection marker")

            until (fun () -> screen.Contains "reply selection marker") "visible reply"

            let checklist =
                [
                    {
                        title = "Check terminal"
                        status = Galatea.Protocol.TodoStatus.InProgress
                    }
                    {
                        title = "Verify 中文 truncation"
                        status = Galatea.Protocol.TodoStatus.Pending
                    }
                ]

            do!
                send (
                    ServerFrame.Event(
                        HostEvent.Session
                            { snapshot with
                                head = Some "reply-call"
                                todos = Some checklist
                            }
                    )
                )

            until (fun () -> screen.Contains "▸ 0/2 · Check terminal") "collapsed todo"
            write "checklist draft"
            until (fun () -> screen.Contains "checklist draft") "draft with todo"
            clickTextButton 0 "▸ 0/2 · Check terminal"
            until (fun () -> screen.Contains "○ Verify 中文 truncation") "todo expanded by mouse"
            write "\r"
            until (fun () -> not (screen.Contains "○ Verify 中文 truncation")) "todo collapsed by Enter"
            Expect.isTrue (screen.Contains "checklist draft") "toggle preserves the draft"

            do!
                send (
                    ServerFrame.Event(
                        HostEvent.Session
                            { snapshot with
                                head = Some "reply-call"
                            }
                    )
                )

            until (fun () -> not (screen.Contains "▸ 0/2 · Check terminal")) "clear removes the todo strip"
            clickTextButton 0 "checklist draft"
            write "\u0005\u0015"
            until (fun () -> not (screen.Contains "checklist draft")) "draft can still be edited"
            settle ()

            do!
                send (
                    ServerFrame.Event(
                        HostEvent.Message(
                            HistoryResponseFixtures.user workflowSession "earlier-prompt" None 1L "retained prompt"
                        )
                    )
                )

            write "\u0012"

            until
                (fun () -> screen.Contains "⌕ " && screen.Contains "Search history…")
                "Ctrl+R searches in the composer"

            write "retained"
            until (fun () -> screen.Contains "❯ retained prompt") "the filtered prompt is selected"
            write "\r"

            until
                (fun () ->
                    screen.Rows
                    |> Array.exists (fun row -> row.StartsWith("❯ retained prompt", StringComparison.Ordinal)))
                "Enter recalls the selected prompt to the composer"

            write "\u0015"
            settle ()
            write "\u0010search\r"
            settle ()
            write "selection\r"

            let! history =
                expectRequest "conversation search" (fun request ->
                    text "op" request = "session.history"
                    && text "args.view.conversation_query.query" request = "selection")

            Expect.equal (text "args.session" history) workflowSession "search targets current conversation"

            do!
                respond
                    "history"
                    (text "id" history)
                    """{"entries":[{"id":"stream:reply-call","text":"reply selection marker"}]}"""

            until (fun () -> screen.Contains "Assistant · reply selection marker") "visible search hit"
            Expect.isTrue (screen.Contains "◇ Search") "search picker is visible before dismissal"
            write "\u001b"

            let! cleared =
                expectRequest "cleared conversation search" (fun request ->
                    text "op" request = "session.history"
                    && ((fieldAt request "args.view.conversation_query.query").IsSome)
                    && text "args.view.conversation_query.query" request = "")

            until
                (fun () -> screen.Contains "◇ Search" && not (screen.Contains "⌕ selection"))
                "first Escape clears the filter"

            do! respond "history" (text "id" cleared) """{"messages":[],"tasks":[]}"""
            write "\u001b"

            untilStable (fun () -> not (screen.Contains "◇ Search")) (TimeSpan.FromMilliseconds 250.) "search dismissed"

            write "\u0010copy\r"

            if remoteClipboard then
                let sent () =
                    screen.Contains "Copy request sent to terminal."

                until (fun () -> screen.Clipboard = [ "reply selection marker" ] && sent ()) "OSC 52 reply and footer"
                until (fun () -> not (sent ())) "OSC 52 confirmation expires while idle"

                do!
                    send (
                        ServerFrame.Event(
                            HostEvent.Session
                                { snapshot with
                                    head = Some "m-reply-call"
                                    budget_limit = Some 1000L
                                }
                        )
                    )

                until (fun () -> screen.Contains "Token budget: 1000.") "session update replaced the old copy notice"

                let row =
                    screen.Rows
                    |> Array.findIndex (fun line -> line.Contains("reply selection marker", StringComparison.Ordinal))

                let column =
                    screen.Rows[row].IndexOf("reply selection marker", StringComparison.Ordinal)

                let initial = screen.Cell(column + 1, row)

                let mouse button offset action =
                    write (sprintf "\u001b[<%d;%d;%d%c" button (column + offset + 1) (row + 1) action)

                mouse 0 0 'M'
                mouse 32 5 'M'
                until (fun () -> screen.Cell(column + 1, row) <> initial) "drag highlights reply"
                mouse 0 5 'm'

                until
                    (fun () -> screen.Clipboard = [ "reply selection marker"; "reply " ] && sent ())
                    "drag release copies selected text"

                clickTextButton 0 "Copy selection"

                until
                    (fun () ->
                        screen.Clipboard = [ "reply selection marker"; "reply "; "reply " ]
                        && screen.Cell(column + 1, row) = initial
                        && sent ())
                    "explicit selection copy clears highlighting after delivery"

                Expect.isFalse (File.Exists clipboard) "remote copy never invokes the available Wayland helper"
            else
                until
                    (fun () -> File.Exists clipboard && File.ReadAllText clipboard = "reply selection marker")
                    "native helper receives the complete reply"

                until (fun () -> screen.Contains "Copied.") "native helper feedback"
                Expect.isEmpty screen.Clipboard "native delivery emits no OSC 52"

            let child =
                { snapshot with
                    session = "child-id"
                    selector = "child"
                    title = Some "Child analysis"
                    parent = Some workflowSession
                }

            do! send (ServerFrame.Event(HostEvent.Session child))
            write "/resume\r"

            let! sessionList =
                expectRequest "session list" (fun request -> text "op" request = "session.list")

            let sessionsBody =
                TestJson.text (
                    SessionPage.create
                        [
                            {
                                snapshot =
                                    { SessionSummary.ofDetail snapshot with
                                        title = Some "Root analysis"
                                    }
                                activity = "Idle"
                                priority = 2L
                                last_activity = 2L
                            }
                            {
                                snapshot = child |> SessionSummary.ofDetail
                                activity = "Idle"
                                priority = 2L
                                last_activity = 3L
                            }
                        ]
                        None
                    : SessionPage
                )

            sessionsResponse <- sessionsBody
            do! respond "sessions" (text "id" sessionList) sessionsBody
            until (fun () -> screen.Contains "▸ Root analysis · Idle") "collapsed child conversation"
            Expect.isFalse (screen.Contains "╰─") "children start collapsed"
            write "\u001b[C"
            until (fun () -> screen.Contains "╰─") "Right reveals child conversation"
            write "\u001b[B"
            pump false
            write "\r"

            let! childHistory =
                expectRequest "child history" (fun request ->
                    text "op" request = "session.history"
                    && text "args.session" request = "child-id")

            Expect.contains backend.Subscriptions (Some "child-id") "selection subscribes before reading child history"
            do! respond "history" (text "id" childHistory) """{"messages":[],"tasks":[]}"""
            settle ()

            do!
                send (
                    ServerFrame.Event(
                        HostEvent.Message(
                            HistoryResponseFixtures.assistant
                                "child-id"
                                "a1"
                                None
                                4L
                                ""
                                [
                                    HistoryResponseFixtures.call "tool-call" "demo.inspect" "inspection argument marker"
                                ]
                        )
                    )
                )

            do!
                send (
                    ServerFrame.Event(
                        HostEvent.Task(
                            HistoryResponseFixtures.task "child-id" "t1" "tool-call" "demo.inspect" TaskRunState.Running
                        )
                    )
                )

            until (fun () -> screen.Contains "demo.inspect") "visible child tool"
            write "\u001b[Z"

            let! permissionCycle =
                expectRequest "permission mode cycle" (fun request ->
                    text "op" request = "session.control"
                    && text "args.kind" request = "bind"
                    && text "args.session" request = "child-id"
                    && text "args.change.permission_mode" request = "plan")

            let permissionCycleId = text "id" permissionCycle

            do!
                send (
                    ServerFrame.Event(
                        HostEvent.Session
                            { child with
                                head = Some "a1"
                                binding =
                                    { child.binding with
                                        permission_mode = SessionPermissionMode.Plan
                                    }
                            }
                    )
                )

            do!
                send (
                    ServerFrame.Reply(
                        permissionCycleId,
                        HostReply.Accepted(AdmissionKind.Control, child.session, "control-" + permissionCycleId, 4L)
                    )
                )

            untilStable
                (fun () ->
                    screen.Contains "plan"
                    && not (screen.Contains "Plan · read-only")
                    && screen.Contains "demo.inspect")
                (TimeSpan.FromMilliseconds 250.)
                "accepted permission mode and child tool stay visible"

            let mutable modeColors = []

            for mode, label in
                [
                    SessionPermissionMode.Auto, "auto"
                    SessionPermissionMode.Ask, "ask"
                    SessionPermissionMode.Bypass, "bypass"
                    SessionPermissionMode.Plan, "plan"
                ] do
                do!
                    send (
                        ServerFrame.Event(
                            HostEvent.Session
                                { child with
                                    head = Some "a1"
                                    binding =
                                        { child.binding with
                                            permission_mode = mode
                                        }
                                }
                        )
                    )

                untilStable
                    (fun () -> screen.Rows[23].Contains("── " + label + " ·", StringComparison.Ordinal))
                    (TimeSpan.FromMilliseconds 100.)
                    "permission label in datum"

                let rows = screen.Rows
                let composerRow = rows |> Array.findIndex isComposerRow
                let modeX = rows[23].IndexOf(label, StringComparison.Ordinal)
                let modeColor = (screen.Cell(modeX, 23)).Foreground
                Expect.equal modeColor (screen.Cell(0, composerRow)).Foreground "PTY prompt and datum colors match"
                Expect.isFalse (screen.Contains "Plan · read-only") "PTY has no duplicate Plan badge"
                modeColors <- modeColor :: modeColors

            Expect.equal (List.distinct modeColors |> List.length) 4 "PTY displays all four semantic colors"

            write "\t"
            settle ()
            write "\r"

            // Expanding a call shows its stored outcome; it needs no further read.
            until
                (fun () ->
                    screen.Contains "No output is available yet."
                    && screen.Contains "inspection argument marker")
                "ordinary expansion shows the arguments and outcome"

            Expect.isTrue
                (screen.Contains "inspection argument marker")
                "ordinary expansion includes formatted arguments"

            write "\t"
            settle ()
            write "\u0010message actions\r"
            until (fun () -> screen.Contains "Copy displayed output") "tool context action"
            clickTextButton 0 "Details"
            until (fun () -> screen.Contains "Copy exact arguments") "diagnostics controls"
            until (fun () -> screen.Contains "inspection argument marker") "explicit tool details"
            write "\u001b"
            settle ()
            until (fun () -> screen.Contains "Copy displayed output") "tool context restored"
            write "\u001b"
            settle ()
            write "\u0010settings\r"

            let! settingsQuery =
                expectRequest "session settings" (fun request -> text "op" request = "settings")

            do! respond "settings" (text "id" settingsQuery) settings
            settle ()
            until (fun () -> screen.Contains "◇ Config") "independent Config sheet"

            let configTop () =
                screen.Rows |> Array.findIndex (fun row -> row.Contains "◇ Config")

            let top = configTop ()
            write "/Backdrop"
            until (fun () -> screen.Contains "⌕ Backdrop" && screen.Contains "‹ 60% ›") "Client setting filter"
            Expect.equal (configTop ()) top "filter preserves sheet geometry"
            write "\u001b[B\r"
            until (fun () -> screen.Contains "Percent (0–100)") "exact backdrop dim editor"
            write "\u001537\r"
            until (fun () -> screen.Contains "‹ 37% ›") "exact dim applied from numeric keystrokes"
            write "\u001b"

            until
                (fun () ->
                    screen.Rows[configTop ()].Contains "/ filter"
                    && not (screen.Contains "[Esc Clear filter]"))
                "clear backdrop filter"

            write "/Providers"
            until (fun () -> screen.Contains "⌕ Providers" && screen.Contains "configured") "providers filter"
            write "\u001b[B\r"

            until
                (fun () -> screen.Contains "+ Add provider" && screen.Contains "Anthropic")
                "provider collection and first preset"

            write "\u001b[F"
            until (fun () -> screen.Contains "❯ OpenAI-Compatible") "scroll to the final custom preset"

            write "\u001b"
            until (fun () -> screen.Rows[configTop ()].Contains "⌕ Providers") "collection returns to Config"
            write "\u001b"

            until
                (fun () ->
                    screen.Rows[configTop ()].Contains "/ filter"
                    && not (screen.Contains "[Esc Clear filter]"))
                "clear provider filter"

            write "/1234"
            until (fun () -> screen.Contains "⌕ 1234 (0/") "filter accepts digits"
            write "\r4"
            until (fun () -> screen.Contains "No matching items.") "digits leave the empty list in place"
            clickTextButton 0 "Esc Clear filter"

            until
                (fun () ->
                    screen.Rows[configTop ()].Contains "/ filter"
                    && not (screen.Contains "[Esc Clear filter]"))
                "Escape button restores list"

            write "/model"

            until
                (fun () ->
                    screen.Contains "⌕ model"
                    && screen.Contains "Classifier model"
                    && screen.Contains "Avatar model")
                "model filter spans groups"

            write "\u001b[B\r"
            until (fun () -> screen.Contains "Select model") "shared model picker"

            let! pickerQuery =
                expectRequest "session picker settings" (fun request ->
                    text "op" request = "settings" && text "args.kind" request = "get")

            do! respond "settings" (text "id" pickerQuery) settings
            until (fun () -> screen.Contains "Gateway custom-model · custom-model") "reopen uses the cached catalog"
            write "\u001b"

            until
                (fun () -> screen.Contains "◇ Config" && screen.Rows[configTop ()].Contains "⌕ model")
                "model picker returns to the Config filter"

            write "\u001b"

            until
                (fun () ->
                    screen.Rows[configTop ()].Contains "/ filter"
                    && not (screen.Contains "[Esc Clear filter]"))
                "clear model filter"

            write "/Token budget"
            until (fun () -> screen.Rows[configTop ()].Contains "⌕ Token budget") "budget filter"
            write "\u001b[B\r"

            let! rootQuery =
                expectRequest "root Config settings" (fun request ->
                    text "op" request = "settings" && text "args.kind" request = "get")

            do! respond "settings" (text "id" rootQuery) settings

            until
                (fun () -> (backend.Subscriptions.ToArray() |> Array.tryLast) = Some(Some workflowSession))
                "child budget visits root Config"

            until (fun () -> screen.Rows[configTop ()].Contains "/ filter") "root Config list"
            write "/Token budget"
            until (fun () -> screen.Rows[configTop ()].Contains "⌕ Token budget") "root budget filter"
            write "\u001b[B\r"
            until (fun () -> screen.Contains "Total token limit" && screen.Contains "[Save]") "compact budget editor"
            write "\u001b"

            until
                (fun () -> screen.Contains "◇ Config" && not (screen.Contains "Total token limit"))
                "budget returns to Config"

            write "\u001b"

            until
                (fun () -> screen.Contains "◇ Config" && not (screen.Contains "[Esc Clear filter]"))
                "clear retained filter"

            write "\u001b"

            until
                (fun () ->
                    (backend.Subscriptions.ToArray() |> Array.tryLast) = Some(Some "child-id")
                    && screen.Rows[configTop ()].Contains "⌕ Token budget")
                "root Config restores the child's filter"

            write "\u001b"

            until
                (fun () -> screen.Contains "◇ Config" && not (screen.Contains "[Esc Clear filter]"))
                "clear child filter"

            write "\u001b"
            until (fun () -> not (screen.Contains "◇ Config")) "Config closes"
            write "/status\r"

            let! status =
                expectRequest "independent host status" (fun request -> text "op" request = "host.status")

            do! send (ServerFrame.Reply(text "id" status, HostReply.HostStatus(QueryResponseFixtures.hostStatus)))
            until (fun () -> screen.Contains "◇ Status" && screen.Contains "connected") "status inspector"
            Expect.isFalse (screen.Contains "Launch mode") "Status omits internal launch mode"
            Expect.isFalse (screen.Contains "Copy full status") "Status omits redundant copy"

            let contextReply audit =
                task {
                    let! query =
                        expectRequest "context breakdown" (fun request ->
                            text "op" request = "session.history"
                            && text "args.view.kind" request = "context")

                    let breakdown =
                        { QueryResponseFixtures.context with
                            cache_audit = audit
                        }

                    do!
                        send (
                            ServerFrame.Reply(
                                text "id" query,
                                HostReply.History(text "args.session" query, HistoryReply.Context breakdown)
                            )
                        )

                    until
                        (fun () -> screen.Contains "◇ Context · 42%" && screen.Contains "Session spend")
                        "context tab displays input usage and stacked session spend"

                    write "\u001b[6~"

                    until
                        (fun () ->
                            not (screen.Contains "reserved output")
                            && screen.Contains "Cache hit"
                            && screen.Contains "25%")
                        "scroll to total cache hit rate"

                    Expect.equal
                        (screen.Contains "Estimated prior-input shortfall")
                        audit.IsSome
                        "audit appears only with recorded usage"

                    write "\u001b[5~"
                    until (fun () -> screen.Contains "reserved output") "scroll back to the context meter"
                }

            write "\u001b"
            until (fun () -> not (screen.Contains "◇ Status")) "Status closes independently"
            write "/context\r"
            do! contextReply None
            write "\u001b"
            until (fun () -> not (screen.Contains "◇ Context")) "Context closes independently"
            write "/status\r"

            let! status =
                expectRequest "host status after returning to the tab" (fun request ->
                    text "op" request = "host.status")

            do! send (ServerFrame.Reply(text "id" status, HostReply.HostStatus(QueryResponseFixtures.hostStatus)))
            write "\u001b"
            settle ()
            until (fun () -> not (screen.Contains "◇ Status")) "Status returns to the conversation"

            write "/context\r"

            do!
                contextReply (
                    Some
                        {
                            recorded_turns = 2
                            comparable_pairs = 1
                            latest_hit_rate = Some 0.75
                            overall_hit_rate = Some 0.5
                            total_usage = QueryResponseFixtures.context.spent
                            estimated_prior_input_shortfall = 2048L
                            notable_shortfalls = 1
                        }
                )

            Expect.isTrue (screen.Contains "cache 75%") "latest turn hit fraction"
            write "c"

            let! compact =
                expectRequest "compact from Context" (fun request ->
                    text "op" request = "session.control" && text "args.kind" request = "compact")

            do!
                send (
                    ServerFrame.Reply(
                        text "id" compact,
                        HostReply.Accepted(AdmissionKind.Control, workflowSession, "compact", 0L)
                    )
                )

            write "t"

            let! capabilities =
                expectRequest "manage tools from Context" (fun request ->
                    text "op" request = "settings" && text "args.kind" request = "capabilities")

            do!
                send (
                    ServerFrame.Reply(
                        text "id" capabilities,
                        HostReply.Capabilities(QueryResponseFixtures.capabilities "child-id")
                    )
                )

            write "\u001b"

            let! refreshed =
                expectRequest "fresh context after closing Manage tools" (fun request ->
                    text "op" request = "session.history"
                    && text "args.view.kind" request = "context")

            let malformed =
                { QueryResponseFixtures.context with
                    estimated_input = -420L
                    mcp_tools_tokens = 0L
                }

            do!
                send (
                    ServerFrame.Reply(
                        text "id" refreshed,
                        HostReply.History(text "args.session" refreshed, HistoryReply.Context malformed)
                    )
                )

            until
                (fun () ->
                    screen.Contains "Context · 0%"
                    && screen.Contains "0 / 1.0k usable"
                    && screen.Contains("[" + String('░', 35) + String('╳', 5) + "]"))
                "refreshed Context clamps malformed usage without breaking the terminal"

            write "\u001b"
            until (fun () -> not (screen.Contains "◇ Context")) "Context returns to the conversation"
            write "/compact preserve file paths"
            write "\u001b[13;2u"
            write "/src/app.fs\r"

            let! focused =
                expectRequest "focused compaction" (fun r -> text "args.kind" r = "compact")

            Expect.equal (text "args.focus" focused) "preserve file paths\n/src/app.fs" "slash argument remains intact"

            do!
                send (
                    ServerFrame.Reply(
                        text "id" focused,
                        HostReply.Accepted(AdmissionKind.Control, text "args.session" focused, "compact", 0L)
                    )
                )

            write "/btw "
            write "\u001b[200~  private question\nwith spaces?  \u001b[201~\r"
            let! side = expectRequest "side question" (fun r -> text "op" r = "session.btw")

            Expect.equal
                (text "args.question" side)
                "private question\nwith spaces?"
                "pasted question preserves slash intent"

            until (fun () -> screen.Contains "Side question" && screen.Contains "Loading") "caller-local panel pending"

            do!
                send (
                    ServerFrame.Reply(text "id" side, HostReply.Btw(text "args.session_id" side, "private side answer"))
                )

            until (fun () -> screen.Contains "private side answer") "panel displays answer"
            write "\u001b"

            until
                (fun () ->
                    not (
                        screen.Contains "Side question"
                        || screen.Contains "private side answer"
                        || screen.Contains "private question"
                    ))
                "Esc dismisses without transcript content"

            write "\u001b[200~/btw pasted whole\u001b[201~\r"

            let! pasted =
                expectRequest "whole-command paste" (fun r -> text "op" r = "session.message")

            Expect.equal (text "args.text" pasted) "/btw pasted whole" "whole-command paste stays literal"

            do!
                send (
                    ServerFrame.Reply(
                        text "id" pasted,
                        HostReply.Accepted(AdmissionKind.Message, text "args.session_id" side, "pasted-input", 9L)
                    )
                )

            write "/btw literal words"
            settle ()
            write "\u001b"
            settle ()
            write "\r"

            let! literal =
                expectRequest "literal slash input" (fun r -> text "op" r = "session.message")

            Expect.equal (text "args.text" literal) "/btw literal words" "Escape bypasses slash dispatch"

            do!
                send (
                    ServerFrame.Reply(
                        text "id" literal,
                        HostReply.Accepted(AdmissionKind.Message, text "args.session_id" side, "literal-input", 10L)
                    )
                )

            let commandFile = Path.Combine(data, "command.txt")

            write (
                "!if (: 2>/dev/null </dev/tty); then printf UNEXPECTED_TTY; else printf LOCAL_COMMAND > "
                + commandFile
                + "; fi\r"
            )

            until
                (fun () -> File.Exists commandFile && File.ReadAllText commandFile = "LOCAL_COMMAND")
                "noninteractive local command completion"

            Expect.equal (File.ReadAllText commandFile) "LOCAL_COMMAND" "local command ran in the displayed directory"
            until (fun () -> screen.Contains "! Shell") "Shell composer stays visible"
            write "\u001b"
            settle ()

            let! shellShare =
                expectRequest "local command share" (fun request ->
                    text "op" request = "session.message"
                    && (TestJson.payload request).GetProperty("context_only").GetBoolean())

            Expect.equal (text "args.target.id" shellShare) "child-id" "shell output shares with the selected child"
            write "\u0004"
            settle ()
            Expect.isNone pty.ExitStatus "the client waits for shell-share admission before exiting"

            do!
                send (
                    ServerFrame.Reply(
                        text "id" shellShare,
                        HostReply.Accepted(AdmissionKind.Message, "child-id", "shell-input", 5L)
                    )
                )

            do! awaitSocketClientExit backend pty
            return Expect.equal pty.ExitStatus (Some 0) ("PTY workflow exits cleanly: " + tail ())
        finally
            driver |> Option.iter (fun pty -> pty.Close())

            if Directory.Exists data then
                Directory.Delete(data, true)
    }

let private runProviderWorkflow () =
    Fixtures.withDirectory "galatea-pty-provider-" (fun root ->
        task {
            use provider = new MockProviderServer()
            let data = Path.Combine(root, "data")
            provider.Configure data

            File.WriteAllText(
                Path.Combine(data, "config.json"),
                TestJson.text (
                    TestJson.objectValue
                        [
                            "providers", box (provider.Providers)
                            "model", box (provider.ModelConfig)
                            "mcp",
                            box (
                                [
                                    (TestJson.objectValue
                                        [
                                            "prefix", box ("startup_probe")
                                            "command", box (Path.Combine(root, "missing-helper"))
                                        ])
                                ]
                            )
                        ]
                )
            )

            use host = Fixtures.startApp data root [ "host" ]
            host.StandardInput.Close()
            let errors = host.StandardError.ReadToEndAsync()

            return!
                Galatea.TestSupport.withAsyncCleanup
                    (fun () ->
                        task {
                            do!
                                Fixtures.eventually 10. "shared host ready" (fun () ->
                                    host.HasExited || Fixtures.hasSharedHost data)

                            if host.HasExited then
                                let! detail = errors
                                failtest detail

                            let imagePath = Path.Combine(root, "fixture image.png")

                            do File.WriteAllBytes(imagePath, ImageFixture.solidPng 2 2 ImageFixture.Colors.coral)

                            let clipboard = Path.Combine(root, "wl-paste")
                            let selection = Path.Combine(root, "clipboard-uri")
                            File.WriteAllText(selection, Uri(imagePath).AbsoluteUri + "\r\n")

                            File.WriteAllText(
                                clipboard,
                                """#!/bin/sh
case "$1" in
    --list-types) printf 'text/uri-list\n' ;;
    --no-newline) cat "$GALATEA_TEST_CLIPBOARD_URI" ;;
    *) exit 1 ;;
esac
"""
                            )

                            File.SetUnixFileMode(clipboard, UnixFileMode.UserRead ||| UnixFileMode.UserExecute)

                            let inheritedPath =
                                Environment.GetEnvironmentVariable "PATH"
                                |> Option.ofObj
                                |> Option.defaultValue "/usr/bin:/bin"

                            let editor = Path.Combine(root, "fixture-editor.sh")

                            let editorTemp =
                                Directory.CreateDirectory(Path.Combine(root, "editor cache 'quoted'"))

                            File.WriteAllText(
                                editor,
                                """test -t 0
test -t 1
test -t 2
case "$1" in "$TMPDIR"/galatea-editor-*/draft.md) ;; *) exit 7 ;; esac
test "$(stat -c %a "$1")" = 600
test "$(stat -c %a "$(dirname "$1")")" = 700
if [ "$(cat "$1")" = "interrupt PTY draft" ]; then
    trap ': > "$TMPDIR/interrupt-received"; exit 130' INT
    : > "$TMPDIR/interrupt-ready"
    while :; do sleep 1; done
fi
test "$(cat "$1")" = "initial PTY draft"
printf 'edited PTY draft' > "$1"
"""
                            )

                            let runClient arguments previous editAndAttach =
                                task {
                                    let env =
                                        Map.ofList
                                            [
                                                "EDITOR", "/bin/sh -e '" + editor + "'"
                                                "VISUAL", ""
                                                "TMPDIR", editorTemp.FullName
                                                "PATH", root + ":" + inheritedPath
                                                "WSL_DISTRO_NAME", ""
                                                "WSL_INTEROP", ""
                                                "WAYLAND_DISPLAY", "fixture"
                                                "GALATEA_TEST_CLIPBOARD_URI", selection
                                            ]

                                    let pty =
                                        PtyDriver(
                                            (fun () -> startClientWith arguments root data env),
                                            ReplyPerChunk "\u001b]11;rgb:0000/0000/0000\u0007",
                                            "PTY input"
                                        )

                                    let screen = pty.Screen
                                    let write = pty.Write
                                    let readScreen = pty.ReadScreen

                                    let screenShows text =
                                        readScreen ()
                                        screen.Contains text

                                    let waitForExitCondition label condition =
                                        task {
                                            try
                                                do!
                                                    Fixtures.eventually 8. label (fun () ->
                                                        readScreen ()
                                                        condition ())
                                            with :? AssertException as failure ->
                                                failtestf
                                                    "%s\nScreen:\n%s"
                                                    failure.Message
                                                    (String.concat "\n" screen.Rows)
                                        }

                                    try
                                        match previous with
                                        | None ->
                                            do!
                                                Fixtures.eventually 8. "provider client ready" (fun () ->
                                                    screenShows "❯ ")

                                            write "PTY provider smoke\r"

                                            do!
                                                Fixtures.eventually 8. "SSE model reply and token usage" (fun () ->
                                                    screenShows "Mock reply: PTY provider smoke"
                                                    && screen.Contains "20 tok")
                                        | Some expected ->
                                            do!
                                                Fixtures.eventually 8. "selected Session history" (fun () ->
                                                    screenShows expected)

                                            write "/warnings\r"

                                            do!
                                                Fixtures.eventually
                                                    8.
                                                    "startup notices survive the selection probe"
                                                    (fun () ->
                                                        screenShows "Hide notice" && screen.Contains "startup_probe")

                                            clickStableText screen readScreen write 0 "Hide notice"
                                            write "\u001b"

                                            do!
                                                Fixtures.eventually 8. "return to the Session from Alerts" (fun () ->
                                                    screenShows "❯ " && not (screen.Contains "startup_probe"))

                                        write "interrupt PTY draft"

                                        do!
                                            Fixtures.eventually 8. "draft ready for editor interruption" (fun () ->
                                                screenShows "interrupt PTY draft")

                                        write "\u0007"

                                        let interruptReady = Path.Combine(editorTemp.FullName, "interrupt-ready")

                                        let interruptReceived =
                                            Path.Combine(editorTemp.FullName, "interrupt-received")

                                        do!
                                            Fixtures.eventually 8. "editor owns the TTY before Ctrl+C" (fun () ->
                                                File.Exists interruptReady)

                                        write "\u0003"

                                        do!
                                            Fixtures.eventually
                                                8.
                                                "the editor receives SIGINT and the UI resumes after cleanup"
                                                (fun () ->
                                                    screenShows "interrupt PTY draft"
                                                    && File.Exists interruptReceived
                                                    && Array.isEmpty (
                                                        editorTemp.GetFileSystemInfos("galatea-editor-*")
                                                    ))

                                        write " restored"

                                        try
                                            do!
                                                Fixtures.eventually
                                                    8.
                                                    "Ctrl+C returns to the surviving client"
                                                    (fun () -> screenShows "interrupt PTY draft restored")
                                        with error ->
                                            let contents = String.concat "\n" screen.Rows
                                            failtestf "%s\n%s" error.Message contents

                                        File.Delete interruptReady
                                        File.Delete interruptReceived
                                        write "\u0003"

                                        do!
                                            Fixtures.eventually 8. "clear interrupted draft" (fun () ->
                                                readScreen ()
                                                not (screen.Contains "interrupt PTY draft"))

                                        if editAndAttach then
                                            provider.Configure data
                                            write "/reload\r"

                                            do!
                                                Fixtures.eventually 8. "reload confirmation" (fun () ->
                                                    screenShows "Reloaded MCP servers and Skills.")

                                            Expect.equal
                                                provider.RequestCount
                                                1
                                                "attaching and reloading never run a model step"

                                            write "initial PTY draft"

                                            do!
                                                Fixtures.eventually 8. "draft before editor" (fun () ->
                                                    screenShows "initial PTY draft")

                                            write "\u0007"

                                            do!
                                                Fixtures.eventually
                                                    8.
                                                    "external editor used the PTY and returned its draft"
                                                    (fun () -> screenShows "edited PTY draft")

                                            Expect.isEmpty
                                                (editorTemp.GetFileSystemInfos("galatea-editor-*"))
                                                "editor temporary file and directory are removed"

                                            write "\u0003"

                                            do!
                                                Fixtures.eventually 8. "clear edited draft" (fun () ->
                                                    readScreen ()
                                                    not (screen.Contains "edited PTY draft"))

                                            write "\u0016"

                                            do!
                                                Fixtures.eventually 8. "local image pill" (fun () ->
                                                    screenShows "Image: clip-")

                                            write "\r"

                                            do!
                                                Fixtures.eventually 8. "reply to the image-only message" (fun () ->
                                                    screenShows "Mock reply: done")

                                            Expect.equal
                                                provider.ImageCount
                                                1
                                                "Responses received one native input image"

                                            Expect.isTrue
                                                (File.Exists imagePath)
                                                "sending the staged image preserves the source"

                                        // Each mock response charges 20 tokens. The previous idle frame can still be visible.
                                        let usage = if editAndAttach then "40 tok" else "20 tok"

                                        do!
                                            waitForExitCondition
                                                ("idle composer and " + usage + " before Ctrl+D")
                                                (fun () ->
                                                    let rows = screen.Rows
                                                    let composer = rows[rows.Length - 2]
                                                    let horizon = rows[rows.Length - 3]

                                                    horizon.Contains usage
                                                    && composer.StartsWith("❯ ", StringComparison.Ordinal)
                                                    && String.IsNullOrWhiteSpace(composer.Substring(2))
                                                    && not (
                                                        screen.Contains "Working"
                                                        || screen.Contains "Waiting for model"
                                                    ))

                                        write "\u0004"

                                        do!
                                            waitForExitCondition "the attached client exits" (fun () ->
                                                match pty.PollChild() with
                                                | Some status ->
                                                    Expect.equal status 0 "the terminal exits cleanly"
                                                    true
                                                | None -> false)
                                    finally
                                        pty.Close()
                                }

                            do! runClient [ "attach" ] None false
                            use store = Galatea.Agent.Store.Open(Config.storeDirectory data)
                            let session = store.OpenRootSessions() |> List.exactlyOne
                            let expected = Some "Mock reply: PTY provider smoke"
                            do! runClient [ "-c" ] expected false
                            do! runClient [ "-r"; session.selector.Value ] expected true
                            Expect.equal provider.RequestCount 2 "provider sees only the two submissions"

                            let image =
                                store.Path session.id
                                |> List.tryPick (fun message ->
                                    match message.body with
                                    | Galatea.Agent.MessageBody.Input(Galatea.Agent.Source.User,
                                                                      [ Galatea.Agent.Part.Image(Galatea.Agent.FileRef path,
                                                                                                 "image/png") ]) ->
                                        Some path
                                    | _ -> None)
                                |> Option.defaultWith (fun () -> failtest "image-only input was not persisted")

                            Expect.isTrue
                                (File.Exists(Path.Combine(store.SessionDirectory session.id, image)))
                                "native Part.Image points into Session storage"
                        })
                    (fun () ->
                        task {
                            if not host.HasExited then
                                UnixPty.kill (host.Id, 15) |> ignore

                                try
                                    do! host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds 5.)
                                with :? TimeoutException ->
                                    host.Kill true
                                    do! host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds 5.)
                        })
        })

let private spatialSessions =
    let root =
        { QueryResponseFixtures.snapshot "root" with
            title = Some "Spatial root"
        }

    let child id title =
        { root with
            session = id
            selector = id
            parent = Some root.session
            root = root.session
            title = Some title
            state = SessionRunState.Running
        }

    root, child "child-a" "Spatial alpha", child "child-b" "Spatial bravo"

let private spatialGroup =
    let member_ (handle: string) prompt : GroupMember =
        {
            session_id = "group-" + handle
            handle = handle
            workspace = GroupWorkspace.DirRw
            is_coordinator = if handle = "alpha" then true else false
            worktree_id = None
            muted = false
            pending_wakes = 0
            state = Some SessionRunState.Waiting
            turn_active = Some true
            question =
                Some
                    {
                        id = handle + "-approval"
                        kind = QuestionKind.Approval
                        text = prompt
                        options = [ "Approve once"; "Deny" ]
                    }
        }

    {
        group_id = "spatial-group"
        title = "Spatial review"

        archived = false
        updated_at = 0L
        latest_seq = 1L
        members =
            [
                member_ "alpha" "Approve the alpha plan?"
                member_ "bravo" "Approve the bravo plan?"
            ]
    }

let private spatialGroupPost =
    {
        group_id = spatialGroup.group_id
        id = "spatial-post"
        seq = 1L
        sender = GroupSender.User
        content = "Spatial group transcript"
    }

let tryRunSpatialChild (argv: string array) =
    task {
        let groupJourney = argv = [| "--group-pty-child" |]

        if not groupJourney && argv <> [| "--hub-pty-child" |] then
            return None
        else
            let device = TerminalDevice.console () |> Result.defaultWith failwith
            use _device = device :?> IDisposable
            use peer = new ClientConnectionFixture()
            use stop = new CancellationTokenSource(TimeSpan.FromSeconds 20.)
            let root, alpha, bravo = spatialSessions
            let token = stop.Token

            let members =
                spatialGroup.members
                |> List.map (fun member_ ->
                    let snapshot = QueryResponseFixtures.snapshot member_.session_id

                    { snapshot with
                        title = Some("Private " + member_.handle)
                        binding =
                            { snapshot.binding with
                                model = "private-" + member_.handle
                            }
                    })

            let sessions =
                if groupJourney then
                    root :: members
                else
                    [ root; alpha; bravo ]

            for session in sessions do
                do! peer.Notify(ServerFrame.Event(HostEvent.Session session), token)

            let page =
                SessionPage.create
                    [
                        for snapshot in sessions do
                            yield
                                {
                                    snapshot = snapshot |> SessionSummary.ofDetail
                                    activity = ""
                                    priority = 2L
                                    last_activity = 0L
                                }
                    ]
                    None

            let reply () =
                task {
                    while not token.IsCancellationRequested do
                        let! request = peer.ReadRequest token

                        let response =
                            match request with
                            | Request.Settings(id, SettingsRequest.Get _) ->
                                ServerFrame.Reply(id, HostReply.Settings(SettingsFixtures.defaults))
                            | Request.Sessions(id, _) -> ServerFrame.Reply(id, HostReply.Sessions(page))
                            | Request.Group(id, GroupRequest.List(None, None)) ->
                                let groups =
                                    if groupJourney then
                                        [ GroupSummary.ofSnapshot spatialGroup ]
                                    else
                                        []

                                ServerFrame.Reply(id, HostReply.Group(GroupReply.Listed(groups, None)))
                            | Request.Group(id, GroupRequest.Subscribe target) when groupJourney ->
                                ServerFrame.Reply(
                                    id,
                                    HostReply.Group(GroupReply.Subscribed(target |> Option.map (fun _ -> spatialGroup)))
                                )
                            | Request.Group(id, GroupRequest.History _) when groupJourney ->
                                ServerFrame.Reply(
                                    id,
                                    HostReply.Group(
                                        GroupReply.History
                                            {
                                                group_id = spatialGroup.group_id
                                                messages = [ spatialGroupPost ]
                                                next_after = None
                                            }
                                    )
                                )
                            | Request.ReadHistory(id, _) ->
                                ServerFrame.Reply(id, HostReply.History("s", HistoryResponseFixtures.page [] [] None))
                            | _ -> failwithf "Unexpected spatial PTY request: %O" request

                        do! peer.Notify(response, token)
                }

            let client =
                TestTerminalClient.runWith
                    device
                    (ignore, ignore)
                    (fun _ -> Ok())
                    (Directory.GetCurrentDirectory())
                    root.session
                    peer.Connection
                    token

            let responses = reply ()
            let! finished = Task.WhenAny(client, responses)
            do! finished
            stop.Cancel()
            return Some 0
    }

let private runSpatialNavigation groupJourney () =
    task {
        let directory = TestPaths.temporaryPath "hub-pty-"
        Directory.CreateDirectory directory |> ignore

        let launch () =
            startPty
                (Path.Combine(AppContext.BaseDirectory, "Galatea.App.Tests.dll"))
                [
                    if groupJourney then
                        "--group-pty-child"
                    else
                        "--hub-pty-child"
                ]
                directory
                directory
                Map.empty

        let pty =
            PtyDriver(launch, CaptureText(StringBuilder()), "real PTY writes the input bytes")

        let screen = pty.Screen
        let write = pty.Write
        let pump () = pty.Pump false

        let await label ready =
            pty.WaitFor(
                ready,
                AfterPump(TimeSpan.FromSeconds 7.),
                fun () ->
                    failtestf
                        "Spatial PTY expected %s. Clipboard: %O. Screen:\n%s"
                        label
                        screen.Clipboard
                        (String.Join("\n", screen.Rows))
            )

        let visible text =
            await text (fun () -> screen.Contains text)

        let horizon title =
            await title (fun () ->
                let rows = screen.Rows

                rows
                |> Array.tryFindIndexBack isComposerRow
                |> Option.exists (fun index -> index > 0 && rows[index - 1].Contains(title, StringComparison.Ordinal)))

        let textPosition (text: string) =
            let row =
                screen.Rows
                |> Array.findIndex (fun line -> line.Contains(text, StringComparison.Ordinal))

            let column = screen.Rows[row].IndexOf(text, StringComparison.Ordinal)
            column + 1, row + 1

        let mouse button x y action =
            write (sprintf "\u001b[<%d;%d;%d%c" button x y action)

        let click text =
            clickStableText screen pump write 0 text

        try
            if groupJourney then
                horizon "Spatial root"
                write "/groups\r"
                visible "Spatial review ·"
                write "\u001b[1;3C"
                horizon "#Spatial review"
                visible "Spatial group transcript"
                visible "@alpha · Coordinator · dir rw"

                write "xy\u001b[DX"
                visible "❯ xXy"
                write "\u001b[F\u0015"
                await "a cleared group draft" (fun () -> not (screen.Contains "xXy") && not (screen.Contains "❯ y"))

                let x, y = textPosition "Spatial group transcript"
                mouse 0 x y 'M'
                mouse 32 (x + 7) y 'M'
                mouse 0 (x + 7) y 'm'
                visible "Copy selection"
                write "\u001b[D"
                visible "Copy selection"
                Expect.isFalse (screen.Contains "◇ Hub") "selection cannot navigate to the Hub"
                click "Copy selection"

                await "a copied and cleared selection" (fun () ->
                    not (screen.Contains "Copy selection") && screen.Contains "Copied.")

                write "\u001b[1;3C"
                horizon "private-alpha"
                visible "Return to group #Spatial review"
                write "\u001b[1;3B"
                horizon "private-bravo"
                write "\u001b[1;3B"
                horizon "private-alpha"
                write "\u0012"
                visible "Search history…"
                write "\u001b[Dzz"
                visible "⌕ zz"
                visible "private-alpha"
                write "\u001b"
                await "closed prompt history" (fun () -> not (screen.Contains "⌕ zz"))
                write "\u001b[1;3D"
                horizon "#Spatial review"
                write "\u001b[1;3D"
                visible "◇ Hub"
                write "\u001b[1;3D"
                horizon "#Spatial review"

                click "▲ 2 pending"
                visible "Approve the alpha plan?"
                write "\u001b[C"
                visible "Approve the bravo plan?"
                write "\u001b[D"
                visible "Approve the alpha plan?"
            else
                horizon "Spatial root"
                write "xy\u001b[DX"
                visible "❯ xXy"
                write "\u001b[1;3D"
                visible "◇ Hub"
                write "\u001b[1;3D"
                visible "❯ xXy"
                write "\u001b[F\u0015\u001b[D"
                visible "◇ Hub"
                visible "Spatial root"
                write "\u001b[1;3C"
                horizon "Spatial root"
                write "\u001b[1;3C"
                horizon "Spatial alpha"
                write "\u001b[1;3B"
                horizon "Spatial bravo"
                write "\u001b[1;3A"
                horizon "Spatial alpha"
                write "\u001b[D"
                horizon "Spatial root"
        finally
            pty.Close()
            Directory.Delete directory
    }

// These scenarios synchronously pump a real PTY while their socket fixture runs on the pool.
let private runPty (scenario: unit -> Task<unit>) =
    Task.Factory
        .StartNew(
            Func<Task<unit>>(scenario),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default
        )
        .Unwrap()

let private runWorktreeDraft () =
    Fixtures.withDirectory "worktree-pty" (fun directory ->
        task {
            let data = Path.Combine(directory, "data")
            Fixtures.createPrivateDirectory data
            use backend = new PtyBackend(data)

            let pty =
                PtyDriver(
                    (fun () -> startClientWith [ "-w" ] directory data Map.empty),
                    ReplyPerChunk "\u001b]11;rgb:0000/0000/0000\u0007",
                    "PTY accepted worktree draft input"
                )

            try
                let until condition description =
                    pty.WaitFor(
                        condition,
                        BeforePump(TimeSpan.FromSeconds 8.),
                        fun () ->
                            failtestf
                                "Timeout waiting for %s. Screen:\n%s"
                                description
                                (String.Join("\n", pty.Screen.Rows))
                    )

                let startup = backend.NextRequest(until, "startup settings")
                Expect.equal (requireText startup "op") "settings" "worktree launch begins with a draft"

                do!
                    ServerFrame.Reply(requireText startup "id", HostReply.Settings SettingsFixtures.defaults)
                    |> Protocol.encode
                    |> backend.Emit

                until (fun () -> pty.Screen.Contains "❯ " && pty.Screen.Contains "? keys") "composer"
                pty.Write "work in isolation\r"
                let request = backend.NextRequest(until, "first message")
                Expect.equal (requireText request "op") "session.message" "first submission"
                Expect.equal (requireText request "args.target.setup.workdir") directory "launch directory"

                Expect.equal
                    (fieldAt request "args.target.setup.worktree" |> Option.map _.GetBoolean())
                    (Some true)
                    "-w requests a worktree on the first message"
            finally
                pty.Close()
        })

let private runProjectMemoryEditor () =
    Fixtures.withDirectory "project-memory-pty-" (fun directory ->
        task {
            let data = Path.Combine(directory, "data")
            Fixtures.createPrivateDirectory data
            use backend = new PtyBackend(data)
            let memory = ProjectMemory.forWorkspace data directory
            let editor = Path.Combine(directory, "fixture-editor")
            let expected = Path.Combine(data, "editor-expected")
            let output = Path.Combine(data, "editor-output")
            let competing = Path.Combine(data, "competing-memory")

            File.WriteAllText(
                editor,
                """#!/bin/sh
set -eu
test -t 0
test -t 1
test -t 2
test "$1" = --wait
shift
case "$1" in */galatea-editor-*/draft.md) ;; *) exit 7 ;; esac
cmp -s "$1" "$GALATEA_HOME/editor-expected"
if [ -f "$GALATEA_HOME/competing-memory" ]; then
    cat "$GALATEA_HOME/competing-memory" > "$GALATEA_TEST_MEMORY_PATH"
fi
cat "$GALATEA_HOME/editor-output" > "$1"
"""
            )

            File.SetUnixFileMode(editor, UnixFileMode.UserRead ||| UnixFileMode.UserExecute)

            let environment =
                Map.ofList
                    [
                        "VISUAL", ""
                        "EDITOR", editor + " --wait"
                        "GALATEA_TEST_MEMORY_PATH", memory.Path
                    ]

            let pty =
                PtyDriver(
                    (fun () -> startClient directory data environment),
                    ReplyPerChunk "\u001b]11;rgb:0000/0000/0000\u0007",
                    "PTY accepted project memory command"
                )

            try
                let until condition description =
                    pty.WaitFor(
                        condition,
                        BeforePump(TimeSpan.FromSeconds 8.),
                        fun () ->
                            failtestf
                                "Timeout waiting for %s. Screen:\n%s"
                                description
                                (String.concat "\n" pty.Screen.Rows)
                    )

                let startup = backend.NextRequest(until, "startup settings")

                do!
                    ServerFrame.Reply(requireText startup "id", HostReply.Settings SettingsFixtures.defaults)
                    |> Protocol.encode
                    |> backend.Emit

                until (fun () -> pty.Screen.Contains "❯ " && pty.Screen.Contains "? keys") "composer"

                let edit (initial: string) (next: byte[]) feedback =
                    File.WriteAllText(expected, initial)
                    File.WriteAllBytes(output, next)
                    pty.Write "/memory\r"
                    until (fun () -> pty.Screen.Contains feedback) feedback

                edit "" [||] "Project memory unchanged."
                Expect.isFalse (File.Exists memory.Path) "leaving missing project memory empty creates no file"

                let original = "# Project memory\nremember this\n"
                edit "" (Encoding.UTF8.GetBytes original) "Project memory saved."
                Expect.equal (File.ReadAllText memory.Path) original "the persisted file contains the edit"

                File.WriteAllBytes(memory.Path, [||])
                edit "" [||] "Project memory cleared."
                Expect.isFalse (File.Exists memory.Path) "saving empty project memory removes an existing empty file"
                File.WriteAllText(memory.Path, original)

                for invalid, feedback in
                    [
                        [| 255uy |], "valid UTF-8"
                        Encoding.UTF8.GetBytes "bad\u0000text", "NUL"
                        Encoding.UTF8.GetBytes(String.replicate 201 "line\n"), "201 lines"
                        Array.create (16 * 1024 + 1) (byte 'x'), "16385 bytes"
                    ] do
                    edit original invalid feedback
                    Expect.equal (File.ReadAllText memory.Path) original "a failed edit preserves the original"

                let legacy = String.replicate (16 * 1024 + 1) "x"
                File.WriteAllText(memory.Path, legacy)
                edit legacy (Encoding.UTF8.GetBytes original) "Project memory saved."
                Expect.equal (File.ReadAllText memory.Path) original "the editor can shorten a bounded legacy file"

                let originalWithBom = "\uFEFF" + original
                let bomBytes = Encoding.UTF8.GetBytes originalWithBom
                File.WriteAllBytes(memory.Path, bomBytes)
                edit originalWithBom bomBytes "Project memory unchanged."
                Expect.equal (File.ReadAllBytes memory.Path) bomBytes "an unchanged legacy BOM is preserved"

                let newer = original + "updated while the editor was open\n"
                File.WriteAllText(competing, newer)
                edit originalWithBom (Encoding.UTF8.GetBytes "stale draft") "changed while"
                Expect.equal (File.ReadAllText memory.Path) newer "a stale edit preserves the competing update"
                File.Delete competing

                edit newer [||] "Project memory cleared."
                Expect.isFalse (File.Exists memory.Path) "saving an empty buffer removes project memory"
                Expect.isTrue backend.Requests.IsEmpty "editing project memory sends no host request"

                pty.Write "\u0004"
                do! awaitSocketClientExit backend pty
                Expect.equal pty.ExitStatus (Some 0) "the terminal resumes and exits cleanly"
            finally
                pty.Close()
        })

let tests =
    testList
        "terminal PTY"
        [
            testList
                "integration"
                [
                    testCaseTask "setup reads and saves settings on the running host"
                    <| fun () ->
                        Fixtures.withDirectory "setup-host" (fun directory ->
                            task {
                                use backend = new PtyBackend(directory)
                                use stop = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                                let setup = SetupCommand.services directory

                                let snapshot = SettingsFixtures.unconfigured

                                let reply (operation: Task<_>) settings =
                                    task {
                                        do!
                                            Fixtures.eventually 4. "setup settings request" (fun () ->
                                                operation.IsCompleted || not backend.Requests.IsEmpty)

                                        if backend.Requests.IsEmpty then
                                            let! unexpected = operation
                                            failtestf "Setup finished without contacting the host: %O" unexpected

                                        let ok, request = backend.Requests.TryDequeue()
                                        Expect.isTrue ok "host received the request"

                                        do!
                                            ServerFrame.Reply(requireText request "id", HostReply.Settings(settings))
                                            |> Protocol.encode
                                            |> backend.Emit

                                        return Protocol.decode ClientLimits.maxObjectUtf8Bytes (request.GetRawText())
                                    }

                                let reading = setup.settings stop.Token

                                match! reply reading snapshot with
                                | Ok(Request.Settings(_, SettingsRequest.Get None)) -> ()
                                | other -> failtestf "Expected settings read: %O" other

                                let! read = reading
                                Expect.equal read (Ok snapshot) "host owns initial preset readiness"

                                let saved =
                                    { snapshot with
                                        provider_readiness =
                                            Map.ofList
                                                [
                                                    "test",
                                                    {
                                                        credential_present = false
                                                        status = "host credential missing"
                                                    }
                                                ]
                                    }

                                let edits = [ ConfigurationSection.Model None ]
                                let saving = setup.save snapshot.version edits stop.Token

                                match! reply saving saved with
                                | Ok(Request.Settings(_, SettingsRequest.Update(version, sections))) ->
                                    Expect.equal
                                        (version, sections)
                                        (snapshot.version, edits)
                                        "versioned update on same host"
                                | other -> failtestf "Expected host settings update: %O" other

                                let! result = saving
                                Expect.equal result (Ok saved) "updated host readiness is preserved"
                                let stale = setup.save snapshot.version edits stop.Token
                                do! Fixtures.eventually 4. "stale update" (fun () -> not backend.Requests.IsEmpty)
                                let _, request = backend.Requests.TryDequeue()

                                do!
                                    ServerFrame.Problem
                                        {
                                            owner = ProblemOwner.Request(requireText request "id")
                                            code = ProblemCode.Conflict
                                            text = "arbitrary human explanation"
                                        }
                                    |> Protocol.encode
                                    |> backend.Emit

                                match! reply stale saved with
                                | Ok(Request.Settings(_, SettingsRequest.Get None)) -> ()
                                | other -> failtestf "Expected settings refresh, got %O" other

                                let! rejected = stale

                                Expect.equal
                                    rejected
                                    (Error(SetupWizard.SaveFailure.Conflict(Ok saved)))
                                    "setup refreshes by code"
                            })
                    testCaseTask "Hub spatial shortcuts route real PTY escape bytes"
                    <| fun () ->
                        task {
                            if not (OperatingSystem.IsLinux()) then
                                skiptest "Linux PTY required"

                            do! runPty (runSpatialNavigation false)
                        }
                    testCaseTask "group member navigation, selection, history and approval focus work in a real PTY"
                    <| fun () ->
                        task {
                            if not (OperatingSystem.IsLinux()) then
                                skiptest "Linux PTY required"

                            do! runPty (runSpatialNavigation true)
                        }
                    testCaseTask "real client preserves input across streaming, resize, and creation refusal"
                    <| fun () ->
                        task {
                            if not (OperatingSystem.IsLinux()) then
                                skiptest "Linux PTY required"

                            do! runPty (run false)
                        }
                    testCaseTask "first launch, Setup, and read-only sheets work through a real PTY"
                    <| fun () ->
                        task {
                            if not (OperatingSystem.IsLinux()) then
                                skiptest "Linux PTY required"

                            do! runPty (run true)
                        }
                    testCaseTask "interactive -w requests a worktree on the first message"
                    <| fun () ->
                        task {
                            if not (OperatingSystem.IsLinux()) then
                                skiptest "Linux PTY required"

                            do! runPty runWorktreeDraft
                        }
                    testCaseTask "project memory validates and saves edits through the real external editor"
                    <| fun () ->
                        task {
                            if not (OperatingSystem.IsLinux()) then
                                skiptest "Linux PTY required"

                            do! runPty runProjectMemoryEditor
                        }
                    testCaseTask "one interactive workflow runs in a real PTY"
                    <| fun () ->
                        task {
                            if not (OperatingSystem.IsLinux()) then
                                skiptest "Linux PTY required"

                            do! runPty (runKeyboardWorkflow false)
                        }
                    testCaseTask "SSH PTY copies the reply and selection through OSC 52"
                    <| fun () ->
                        task {
                            if not (OperatingSystem.IsLinux()) then
                                skiptest "Linux PTY required"

                            do! runPty (runKeyboardWorkflow true)
                        }
                    testCaseTask "the terminal receives a reply through a real host and local Responses SSE"
                    <| fun () ->
                        task {
                            if not (OperatingSystem.IsLinux()) then
                                skiptest "Linux PTY required"

                            do! runProviderWorkflow ()
                        }
                ]
        ]
