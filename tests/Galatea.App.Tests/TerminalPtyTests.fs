module Galatea.App.TerminalPtyTests

open System
open System.Collections
open System.Collections.Concurrent
open System.IO
open System.Net
open System.Net.Sockets
open System.Runtime.InteropServices
open System.Text
open System.Text.Json
open System.Threading.Tasks
open Expecto
open Galatea.App
open Galatea.App.TerminalInteractionTests
open Galatea.Protocol
open Galatea.Terminal

/// Reconstruct PTY output; raw ANSI diffs do not contain complete visible lines.
type private PtyScreen() =
    let terminal = VirtualTerminal(90, 24)

    let color value =
        match value with
        | Default -> Nullable()
        | Rgb(r, g, b) -> Nullable(TestColor.FromRgb(r, g, b))
        | Indexed index ->
            let r, g, b = ColorPalette.rgbOfIndex index
            Nullable(TestColor.FromRgb(r, g, b))

    member _.Write(bytes: byte[], count: int) =
        terminal.Write(ReadOnlySpan(bytes, 0, count))

    member _.Resize(width, height) = terminal.Resize(width, height)
    member _.Contains(text: string) = terminal.Contains text
    member _.Rows = terminal.Text.Split('\n')

    member _.Cursor =
        if terminal.CursorVisible then
            Some terminal.Cursor
        else
            None

    member _.Cell(x, y) =
        let cell = terminal[x, y]

        { Text = cell.Text
          Foreground = color cell.Style.Foreground
          Background = color cell.Style.Background
          Attributes = cell.Style.Attributes }

    interface IDisposable with
        member _.Dispose() = ()

// PTY reads can expose a partial frame; clicks need coordinates from a stable visible layout.
let private clickStableText (screen: PtyScreen) pump write button (label: string) =
    let deadline = DateTime.UtcNow.AddSeconds 8.
    let mutable location = None
    let mutable stableSince = DateTime.UtcNow
    let mutable ready = false

    while not ready do
        if DateTime.UtcNow >= deadline then
            failtestf "Unstable click target %s. Screen:\n%s" label (String.Join("\n", screen.Rows))

        pump ()
        let rows = screen.Rows

        let next =
            rows
            |> Array.tryFindIndex (fun line -> line.Contains(label, StringComparison.Ordinal))
            |> Option.map (fun row -> rows[row].IndexOf(label, StringComparison.Ordinal) + 1, row + 1)

        if next.IsNone || next <> location then
            stableSince <- DateTime.UtcNow

        location <- next
        ready <- next.IsSome && DateTime.UtcNow - stableSince >= TimeSpan.FromMilliseconds 100.

    let column, line = location.Value
    write (sprintf "\u001b[<%d;%d;%dM\u001b[<%d;%d;%dm" button column line button column line)

[<Struct; StructLayout(LayoutKind.Sequential)>]
type private WindowSize =
    val mutable rows: uint16
    val mutable columns: uint16
    val mutable xPixels: uint16
    val mutable yPixels: uint16

    new(rows, columns) =
        { rows = rows
          columns = columns
          xPixels = 0us
          yPixels = 0us }

[<Struct; StructLayout(LayoutKind.Sequential)>]
type private PollDescriptor =
    val mutable fd: int
    val mutable events: int16
    val mutable returned: int16

    new(fd) = { fd = fd; events = 1s; returned = 0s }

module private Linux =
    [<DllImport("libc", SetLastError = true)>]
    extern int openpty(int& master, int& slave, nativeint name, nativeint termios, nativeint size)

    [<DllImport("libc", SetLastError = true)>]
    extern int ioctl(int fd, nativeint request, WindowSize& size)

    [<DllImport("libc", SetLastError = true)>]
    extern int posix_spawn_file_actions_init(nativeint actions)

    [<DllImport("libc", SetLastError = true)>]
    extern int posix_spawn_file_actions_adddup2(nativeint actions, int source, int target)

    [<DllImport("libc", SetLastError = true)>]
    extern int posix_spawn_file_actions_addclose(nativeint actions, int fd)

    [<DllImport("libc", SetLastError = true)>]
    extern int posix_spawn_file_actions_addchdir_np(
        nativeint actions,
        [<MarshalAs(UnmanagedType.LPUTF8Str)>] string path
    )

    [<DllImport("libc", SetLastError = true)>]
    extern int posix_spawn_file_actions_destroy(nativeint actions)

    [<DllImport("libc", SetLastError = true)>]
    extern int posix_spawnattr_init(nativeint attributes)

    [<DllImport("libc", SetLastError = true)>]
    extern int posix_spawnattr_setflags(nativeint attributes, int16 flags)

    [<DllImport("libc", SetLastError = true)>]
    extern int posix_spawnattr_destroy(nativeint attributes)

    [<DllImport("libc", SetLastError = true)>]
    extern int posix_spawnp(
        int& pid,
        nativeint executable,
        nativeint actions,
        nativeint attributes,
        nativeint argv,
        nativeint environment
    )

    [<DllImport("libc", SetLastError = true)>]
    extern nativeint read(int fd, byte[] buffer, nativeint count)

    [<DllImport("libc", SetLastError = true)>]
    extern nativeint write(int fd, byte[] buffer, nativeint count)

    [<DllImport("libc", SetLastError = true)>]
    extern int poll(PollDescriptor& descriptor, nativeint count, int timeout)

    [<DllImport("libc", SetLastError = true)>]
    extern int close(int fd)

    [<DllImport("libc", SetLastError = true)>]
    extern int kill(int pid, int signal)

    [<DllImport("libc", SetLastError = true)>]
    extern int waitpid(int pid, int& status, int options)

let private checkedCall name result =
    if result <> 0 then
        failwithf "%s failed: %d (errno %d)" name result (Marshal.GetLastPInvokeError())

type private CStringVector(values: string list) =
    let strings = values |> List.map Marshal.StringToCoTaskMemUTF8
    let vector = Marshal.AllocHGlobal((strings.Length + 1) * IntPtr.Size)

    do
        strings
        |> List.iteri (fun index value -> Marshal.WriteIntPtr(vector, index * IntPtr.Size, value))

        Marshal.WriteIntPtr(vector, strings.Length * IntPtr.Size, IntPtr.Zero)

    member _.Pointer = vector
    member _.First = strings.Head

    interface IDisposable with
        member _.Dispose() =
            strings |> List.iter Marshal.FreeCoTaskMem
            Marshal.FreeHGlobal vector

let private startClient repository agentDirectory (environmentOverrides: Map<string, string>) =
    let mutable master = -1
    let mutable slave = -1
    checkedCall "openpty" (Linux.openpty (&master, &slave, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero))

    try
        let mutable size = WindowSize(24us, 90us)
        checkedCall "TIOCSWINSZ" (Linux.ioctl (slave, 0x5414n, &size))
        let actions = Marshal.AllocHGlobal 1024
        let attributes = Marshal.AllocHGlobal 1024

        try
            checkedCall "posix_spawn_file_actions_init" (Linux.posix_spawn_file_actions_init actions)

            try
                for target in 0..2 do
                    checkedCall
                        "posix_spawn_file_actions_adddup2"
                        (Linux.posix_spawn_file_actions_adddup2 (actions, slave, target))

                checkedCall
                    "posix_spawn_file_actions_addclose master"
                    (Linux.posix_spawn_file_actions_addclose (actions, master))

                checkedCall
                    "posix_spawn_file_actions_addclose slave"
                    (Linux.posix_spawn_file_actions_addclose (actions, slave))

                checkedCall
                    "posix_spawn_file_actions_addchdir_np"
                    (Linux.posix_spawn_file_actions_addchdir_np (actions, repository))

                checkedCall "posix_spawnattr_init" (Linux.posix_spawnattr_init attributes)

                try
                    // glibc POSIX_SPAWN_SETSID: give the test client its own session.
                    checkedCall "posix_spawnattr_setflags" (Linux.posix_spawnattr_setflags (attributes, 0x80s))

                    let environment =
                        Environment.GetEnvironmentVariables()
                        |> Seq.cast<DictionaryEntry>
                        |> Seq.map (fun entry -> string entry.Key, string entry.Value)
                        |> Map.ofSeq
                        |> Map.add "GALATEA_HOME" agentDirectory
                        |> Map.add "TERM" "xterm-256color"
                        |> fun inherited ->
                            environmentOverrides
                            |> Map.fold (fun values key value -> Map.add key value values) inherited
                        |> Map.toList
                        |> List.map (fun (key, value) -> key + "=" + value)

                    use arguments =
                        new CStringVector([ "dotnet"; typeof<HostConfiguration>.Assembly.Location; "open" ])

                    use variables = new CStringVector(environment)
                    let mutable pid = 0

                    checkedCall
                        "posix_spawnp"
                        (Linux.posix_spawnp (
                            &pid,
                            arguments.First,
                            actions,
                            attributes,
                            arguments.Pointer,
                            variables.Pointer
                        ))

                    Linux.close slave |> ignore
                    slave <- -1
                    pid, master
                finally
                    Linux.posix_spawnattr_destroy attributes |> ignore
            finally
                Linux.posix_spawn_file_actions_destroy actions |> ignore
        finally
            Marshal.FreeHGlobal attributes
            Marshal.FreeHGlobal actions
    with _ ->
        if slave >= 0 then
            Linux.close slave |> ignore

        if master >= 0 then
            Linux.close master |> ignore

        reraise ()

let private requireText (item: JsonElement) (key: string) =
    item.GetProperty(key).GetString()
    |> Option.ofObj
    |> Option.defaultWith (fun () -> failtestf "Expected a string in %s" key)

/// Keep real HTTP requests pending until the PTY scenario supplies their responses.
type private PtyBackend(directory: string) =
    let listener = new HttpListener()
    let requests = ConcurrentQueue<JsonElement>()
    let errors = ConcurrentQueue<string>()
    let pending = ConcurrentDictionary<string, HttpListenerResponse>()

    let events =
        TaskCompletionSource<HttpListenerResponse>(TaskCreationOptions.RunContinuationsAsynchronously)

    let mutable probed = false

    let endpoint =
        use reservation = new TcpListener(IPAddress.Loopback, 0)
        reservation.Start()
        let port = (reservation.LocalEndpoint :?> IPEndPoint).Port
        $"http://127.0.0.1:{port}/"

    let respond (response: HttpListenerResponse) (packet: string) =
        let bytes = Encoding.UTF8.GetBytes packet
        response.ContentType <- "application/json"
        response.ContentLength64 <- int64 bytes.Length
        response.OutputStream.Write bytes
        response.Close()

    let handle (context: HttpListenerContext) =
        task {
            try
                let path =
                    context.Request.Url
                    |> Option.ofObj
                    |> Option.map _.AbsolutePath
                    |> Option.defaultValue ""

                if context.Request.Headers["Authorization"] <> "Bearer " + String.replicate 64 "a" then
                    context.Response.StatusCode <- 401
                    context.Response.Close()
                elif context.Request.HttpMethod = "GET" && path = "/events" then
                    context.Response.ContentType <- "application/x-ndjson"
                    context.Response.SendChunked <- true

                    let host =
                        Protocol.encode (
                            Notification.Host
                                { instance = "00112233445566778899aabbccddeeff"
                                  mode = HostMode.Shared }
                        )

                    context.Response.OutputStream.Write(Encoding.UTF8.GetBytes(host + "\n"))
                    context.Response.OutputStream.Flush()
                    events.TrySetResult context.Response |> ignore
                elif context.Request.HttpMethod = "POST" && path = "/request" then
                    use reader = new StreamReader(context.Request.InputStream)
                    let! packet = reader.ReadToEndAsync()
                    use document = JsonDocument.Parse packet
                    let request = document.RootElement.Clone()
                    let id = requireText request "id"

                    if not probed then
                        Expect.equal (requireText request "kind") "sessions" "readiness uses a read-only query"
                        Expect.equal (request.GetProperty("page_size").GetInt32()) 1 "readiness limits its result"
                        probed <- true

                        respond
                            context.Response
                            (HostJson.serialize
                                {| kind = "sessions"
                                   id = id
                                   items =
                                    {| entries = Array.empty<obj>
                                       cursor = (None: string option) |} |})
                    else
                        Expect.isTrue (pending.TryAdd(id, context.Response)) "request IDs are unique"
                        requests.Enqueue request
                else
                    context.Response.StatusCode <- 404
                    context.Response.Close()
            with error ->
                errors.Enqueue(error.ToString())
                context.Response.Abort()
        }

    do
        listener.Prefixes.Add endpoint
        listener.Start()

        BackendDiscovery.publish
            directory
            { instance = "00112233445566778899aabbccddeeff"
              endpoint = endpoint
              accessKey = (String.replicate 64 "a") }
        |> Result.defaultWith failtest

    let accepting =
        task {
            try
                while listener.IsListening do
                    let! context = listener.GetContextAsync()
                    handle context |> ignore
            with error ->
                if listener.IsListening then
                    errors.Enqueue(error.ToString())
        }

    member _.Requests = requests
    member _.Errors = errors

    member _.Emit(packet: string) =
        task {
            use document = JsonDocument.Parse packet

            match document.RootElement.TryGetProperty "id" with
            | true, _ ->
                match pending.TryRemove(requireText document.RootElement "id") with
                | true, response -> return respond response packet
                | _ -> return failtestf "No HTTP request awaits response: %s" packet
            | _ ->
                let! response = events.Task.WaitAsync(TimeSpan.FromSeconds 10.)
                let bytes = Encoding.UTF8.GetBytes(packet + "\n")
                response.OutputStream.Write bytes
                return response.OutputStream.Flush()
        }

    member this.FinishHistoryReads() =
        task {
            let mutable draining = true

            while draining do
                match requests.TryDequeue() with
                | true, request ->
                    Expect.equal (requireText request "kind") "history" "exit only leaves background history reads"

                    do!
                        this.Emit(
                            HostJson.serialize
                                {| kind = "history"
                                   view = "conversation"
                                   id = requireText request "id"
                                   items =
                                    {| entries = Array.empty<obj>
                                       snapshot = (None: string option)
                                       cursor = (None: string option) |} |}
                        )

                | _ -> draining <- false

            return ()
        }

    interface IAsyncDisposable with
        member _.DisposeAsync() =
            ValueTask(
                task {
                    listener.Close()
                    do! accepting
                    return BackendDiscovery.remove directory "00112233445566778899aabbccddeeff"
                }
                :> Task
            )

let private run () =
    task {
        let repository = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "../.."))

        let data =
            Path.Combine(Path.GetTempPath(), "galatea-tui-pty-" + Guid.NewGuid().ToString("N"))

        let agent = Path.Combine(data, "galatea")
        Directory.CreateDirectory agent |> ignore
        let mutable master = -1
        let mutable pid = 0
        let mutable exitStatus: int option = None

        try
            use backend = new PtyBackend(agent)
            let childPid, masterFd = startClient repository agent Map.empty
            pid <- childPid
            master <- masterFd
            let requests = backend.Requests
            let readerErrors = backend.Errors
            use output = new MemoryStream()
            use screen = new PtyScreen()

            let outputText () =
                Encoding.UTF8.GetString(output.ToArray())

            let tail () =
                let value = outputText ()
                value.Substring(max 0 (value.Length - 3000))

            let writeBytes (bytes: byte[]) =
                let written = Linux.write (master, bytes, nativeint bytes.Length)
                Expect.equal written (nativeint bytes.Length) "PTY accepted input"

            let write (text: string) =
                writeBytes (Encoding.UTF8.GetBytes text)

            let mutable cursorSearch = 0
            let mutable backgroundSearch = 0

            let pollChild () =
                if exitStatus.IsNone then
                    let mutable status = 0
                    let found = Linux.waitpid (pid, &status, 1)

                    if found = pid then
                        exitStatus <- Some status

            let pump allowExit =
                let mutable descriptor = PollDescriptor(master)
                let ready = Linux.poll (&descriptor, 1n, 20)

                if ready > 0 && descriptor.returned &&& 1s <> 0s then
                    let chunk = Array.zeroCreate<byte> 65536
                    let count = int (Linux.read (master, chunk, nativeint chunk.Length))

                    if count > 0 then
                        output.Write(chunk, 0, count)
                        screen.Write(chunk, count)
                        let rendered = outputText ()
                        let query = rendered.IndexOf("\u001b[6n", cursorSearch, StringComparison.Ordinal)

                        if query >= 0 then
                            write "\u001b[1;1R"
                            cursorSearch <- query + 4

                        let backgroundQuery =
                            rendered.IndexOf("\u001b]11;?", backgroundSearch, StringComparison.Ordinal)

                        if backgroundQuery >= 0 then
                            write "\u001b]11;rgb:fafa/f8f8/f5f5\u001b\\"
                            backgroundSearch <- backgroundQuery + 6

                pollChild ()

                if not allowExit && exitStatus.IsSome then
                    failtestf "client exited %A: %s" exitStatus (tail ())

            let until condition description =
                let deadline = DateTime.UtcNow.AddSeconds 8.

                while not (condition ()) do
                    if DateTime.UtcNow > deadline then
                        failtestf "timeout: %s. Screen:\n%s" description (String.Join("\n", screen.Rows))

                    pump false

            let clickTextButton label =
                clickStableText screen (fun () -> pump false) write 0 label

            let nextRequest () =
                until (fun () -> not requests.IsEmpty || not readerErrors.IsEmpty) "request"

                match readerErrors.TryDequeue() with
                | true, error -> failtestf "HTTP backend failed: %s" error
                | _ -> ()

                match requests.TryDequeue() with
                | true, request -> request
                | _ -> failtest "HTTP backend ended without request"

            let emit packet = task { return! backend.Emit packet }

            let nextWorkRequest =
                let rec nextWorkRequest () =
                    task {
                        let request = nextRequest ()

                        match requireText request "kind" with
                        | "settings" ->
                            do!
                                emit (
                                    Protocol.encode (
                                        Notification.Settings(
                                            requireText request "id",
                                            { SettingsFixtures.defaults with
                                                saved =
                                                    { SettingsFixtures.defaults.saved with
                                                        model = "fake" }
                                                effective =
                                                    { SettingsFixtures.defaults.effective with
                                                        model = "fake" } }
                                        )
                                    )
                                )

                            return! nextWorkRequest ()
                        | "history" ->
                            do!
                                emit (
                                    "{\"kind\":\"history\",\"view\":\"conversation\",\"id\":"
                                    + JsonSerializer.Serialize(requireText request "id")
                                    + ",\"items\":{\"entries\":[]}}"
                                )

                            return! nextWorkRequest ()
                        | _ -> return request
                    }

                nextWorkRequest

            until (fun () -> screen.Contains "Message Galatea" && screen.Contains "Shared") "initial render"

            until
                (fun () ->
                    let rows = screen.Rows

                    let composerY =
                        rows |> Array.findIndexBack (fun row -> row.TrimStart().StartsWith("┃ "))

                    backgroundSearch > 0
                    && rows[22].Contains "Ctrl+P commands"
                    && String.IsNullOrWhiteSpace rows[23]
                    && not (String.IsNullOrWhiteSpace rows[composerY - 1])
                    && String.IsNullOrWhiteSpace rows[composerY + 1])
                "reported light background and stable idle footer"

            let initialRows = screen.Rows
            let initialRibbon = initialRows[0]

            let directoryName =
                Path.GetFileName(repository.TrimEnd(Path.DirectorySeparatorChar))
                |> Option.ofObj
                |> Option.defaultWith (fun () -> failtest "Repository path has no directory name.")

            Expect.isGreaterThan backgroundSearch 0 "the real console adapter queried its host background"
            Expect.isFalse (screen.Contains "New session") "the draft has no placeholder session title"
            Expect.isFalse (initialRibbon.Contains "Idle") "PTY top ribbon omits routine state"
            Expect.stringContains initialRibbon directoryName "PTY top ribbon identifies the working directory"
            Expect.stringContains initialRibbon "Shared" "PTY top ribbon identifies shared host mode"
            let ribbonX = initialRibbon.IndexOf(directoryName, StringComparison.Ordinal)

            Expect.equal
                (screen.Cell(ribbonX, 0)).Background
                (Nullable())
                "top ribbon leaves the host background visible in Auto mode"

            Expect.isFalse (screen.Contains "Describe what you want to do.") "PTY startup has no introduction"
            Expect.stringContains initialRibbon "New conversation" "PTY top ribbon shows draft title"

            Expect.equal (screen.Cell(0, 0)).Background (Nullable()) "empty space leaves background to the host"
            Expect.isFalse (screen.Contains "/sessions to resume") "PTY startup omits the old history hint"

            let composerY =
                initialRows |> Array.findIndexBack (fun row -> row.TrimStart().StartsWith("┃ "))

            let initialHorizon = initialRows[composerY - 1]
            Expect.isFalse (initialHorizon.Contains "Idle") "PTY idle horizon omits routine state"
            Expect.equal composerY 20 "borderless editor leaves a blank row before footer hints"
            Expect.isTrue (String.IsNullOrWhiteSpace initialRows[composerY + 1]) "PTY composer gap is blank"
            Expect.isTrue (initialRows[composerY - 1].StartsWith("─")) "PTY horizon draws a full-width rule"
            Expect.isFalse (initialRows |> Array.exists isComposerBorder) "input has no enclosing border"
            Expect.stringContains initialRows[22] "Ctrl+P commands" "idle footer advertises command discovery"
            Expect.isTrue (String.IsNullOrWhiteSpace initialRows[23]) "PTY outer footer row stays blank"
            write "hello\r"
            let! first = nextWorkRequest ()
            Expect.equal (requireText first "kind") "message" "first submission"
            Expect.equal (requireText first "text") "hello" "first message text"
            let selected = requireText first "session"

            do!
                emit (
                    "{\"kind\":\"accepted\",\"id\":"
                    + JsonSerializer.Serialize(requireText first "id")
                    + ",\"session\":\"s\",\"input\":\"i\",\"sequence\":1}"
                )

            let snapshot = QueryResponseFixtures.snapshot "s"

            do!
                emit (
                    Protocol.encode (
                        Notification.Session
                            { snapshot with
                                instance = "00112233445566778899aabbccddeeff"
                                revision = 1L
                                selector = selected
                                title = Some "Fix login"
                                state = SessionRunState.Working
                                binding =
                                    { snapshot.binding with
                                        model = "fake"
                                        workdir = repository }
                                running_calls = 1
                                context =
                                    { estimated_tokens = Some 10L
                                      window_tokens = 1000L } }
                    )
                )


            do!
                emit
                    "{\"kind\":\"call\",\"session\":\"s\",\"call\":\"turn\",\"target\":\"model\",\"state\":\"running\",\"sequence\":2}"

            let draft = "中文草稿\nsecond line"
            write ("\u001b[200~" + draft + "\u001b[201~")

            do!
                emit (
                    "{\"kind\":\"delta\",\"session\":\"s\",\"turn\":\"turn\",\"content_kind\":\"text\",\"text\":"
                    + JsonSerializer.Serialize(
                        String.concat "\n" [ for n in 1..50 -> $"line-{n}" ] + "\nstream-visible"
                    )
                    + "}"
                )

            until (fun () -> screen.Contains "stream-visible") "stream while editing"
            let activeRows = screen.Rows

            let activeComposerY =
                activeRows
                |> Array.findIndexBack (fun row ->
                    row.StartsWith("┃ ", StringComparison.Ordinal)
                    || row.StartsWith("┃· ", StringComparison.Ordinal))

            Expect.isFalse (screen.Contains "Describe what you want to do.") "conversation contains no introduction"

            let activeRibbon = activeRows[0]
            let activeHorizon = activeRows[activeComposerY - 1]

            Expect.stringContains activeRibbon "Fix login" "the actual Session title appears in the top ribbon"
            Expect.stringContains activeHorizon "fake" "wide horizon keeps the configured model"
            Expect.isFalse (activeRibbon.Contains "working") "routine work state stays out of ribbon"
            Expect.isFalse (activeHorizon.Contains "working") "routine work state stays out of horizon"
            Expect.stringContains activeRows[22] "Demo echo" "the notice takes priority over key hints"
            clickTextButton "Details"
            until (fun () -> screen.Contains "Hide notice") "notice details"
            clickTextButton "Hide notice"
            until (fun () -> not (screen.Rows[22].Contains "Demo echo")) "notice hidden"
            clickTextButton "Back"
            until (fun () -> screen.Rows[22].Contains "Interrupt") "active execution controls"
            Expect.stringContains screen.Rows[22] "Interrupt" "active execution has contextual controls"
            Expect.isTrue (String.IsNullOrWhiteSpace screen.Rows[23]) "active footer keeps its outer blank row"
            Expect.isGreaterThan activeComposerY 17 "accepted message keeps editor at bottom"
            Expect.isFalse (activeRows |> Array.exists isComposerBorder) "active editor remains borderless"

            Expect.isTrue
                (screen.Rows[0].Contains "Fix login"
                 && screen.Rows[activeComposerY - 1].Contains "fake")
                "active context reuses top ribbon and composer horizon"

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
                 |> Array.exists (fun request -> requireText request "kind" = "message"))
                "pasted newline did not submit a message"

            do!
                emit
                    "{\"kind\":\"reply\",\"session\":\"s\",\"call\":\"reply\",\"sequence\":3,\"text\":\"committed-answer\",\"turn\":\"turn\"}"


            let completionRead =
                let rec completionRead () =
                    task {
                        let request = nextRequest ()

                        if
                            (requireText request "kind" = "history"
                             && Galatea.Tui.ClientJson.text "view" request = "record_text")
                        then
                            return request
                        else
                            Expect.equal
                                (requireText request "kind")
                                "history"
                                "only history reads precede confirmation"

                            do!
                                emit (
                                    "{\"kind\":\"history\",\"view\":\"conversation\",\"id\":"
                                    + JsonSerializer.Serialize(requireText request "id")
                                    + ",\"items\":{\"entries\":[]}}"
                                )

                            return! completionRead ()
                    }

                completionRead

            let! confirmation = completionRead ()
            let exact = "committed-answer"

            let response =
                HostJson.serialize
                    {| kind = "history"
                       view = "record_text"
                       id = requireText confirmation "id"
                       items =
                        {| entry = Galatea.Tui.ClientJson.text "entry" confirmation
                           field = "text"
                           range_start = 0
                           range_end = Encoding.UTF8.GetByteCount exact
                           total_bytes = Encoding.UTF8.GetByteCount exact
                           complete = true
                           text = exact |} |}

            do! emit response
            until (fun () -> screen.Contains "committed-answer") "committed reply"
            let mutable resized = WindowSize(18us, 40us)
            screen.Resize(40, 18)
            checkedCall "resize PTY" (Linux.ioctl (master, 0x5414n, &resized))
            checkedCall "SIGWINCH" (Linux.kill (pid, 28))
            let mutable narrowRows = [||]

            until
                (fun () ->
                    let rows = screen.Rows

                    let composerY =
                        rows
                        |> Array.tryFindIndexBack (fun row -> row.StartsWith("┃", StringComparison.Ordinal))

                    let ready =
                        rows.Length >= 18
                        && rows[0].Contains "Fix login"
                        && (composerY |> Option.exists (fun y -> y > 0 && rows[y - 1].Contains "fake"))
                        && not (rows |> Array.exists isComposerBorder)

                    if ready then
                        narrowRows <- rows

                    ready)
                "narrow status"

            let narrowRibbon = narrowRows[0]

            let narrowComposerY =
                narrowRows
                |> Array.findIndexBack (fun row -> row.StartsWith("┃", StringComparison.Ordinal))

            let narrowHorizonY = narrowComposerY - 1
            let narrowStatus = narrowRows[narrowHorizonY]
            Expect.isFalse (narrowRibbon.Contains "New session") "PTY narrow view has no placeholder heading"
            Expect.isFalse (narrowRibbon.Contains "working") "PTY narrow ribbon omits routine execution state"
            Expect.isFalse (narrowStatus.Contains "working") "PTY narrow status omits routine execution state"
            Expect.stringContains narrowRibbon "Fix login" "narrow top ribbon retains the Session title"
            Expect.stringContains narrowRibbon "Shared" "narrow top ribbon retains shared host mode"
            Expect.stringContains narrowStatus "fake" "narrow status leaves room for the configured model"

            Expect.isTrue
                (narrowRows[narrowComposerY + 1].Contains "second line")
                "PTY narrow multiline editor remains above the composer gap"

            Expect.isTrue
                (String.IsNullOrWhiteSpace narrowRows[narrowComposerY + 2]
                 || narrowRows[narrowComposerY + 2].StartsWith("─", StringComparison.Ordinal))
                "narrow composer boundary sits below the editor"

            Expect.isTrue (String.IsNullOrWhiteSpace narrowRows[17]) "narrow outer footer row is blank"
            write "\r"
            let! submitted = nextWorkRequest ()
            Expect.equal (requireText submitted "text") draft "multiline paste survives output and resize"
            Expect.equal (requireText submitted "session_id") "s" "follow-up uses admitted Session ID"

            do!
                emit (
                    "{\"kind\":\"accepted\",\"id\":"
                    + JsonSerializer.Serialize(requireText submitted "id")
                    + ",\"session\":\"s\",\"input\":\"followup-input\",\"sequence\":4}"
                )

            let expected = "abcdefghijklmnopqrstuvwxyz0123456789"

            for index, character in expected |> Seq.indexed do
                write (string character)

                do!
                    emit (
                        $"{{\"kind\":\"delta\",\"session\":\"s\",\"turn\":\"turn2\",\"content_kind\":\"text\",\"text\":\"background-{index}\"}}"
                    )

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
            Expect.equal (requireText typed "text") expected "no input lost while output enters scrollback"

            do!
                emit (
                    "{\"kind\":\"accepted\",\"id\":"
                    + JsonSerializer.Serialize(requireText typed "id")
                    + ",\"session\":\"s\",\"input\":\"typed-input\",\"sequence\":5}"
                )

            write "\u001b"
            let! interrupted = nextWorkRequest ()
            Expect.equal (requireText interrupted "kind") "control" "Escape stops active work"
            Expect.equal (requireText interrupted "control") "cancel" "Escape requests Session cancellation"
            Expect.equal (requireText interrupted "session") "s" "Escape targets the current Session"

            do!
                emit (
                    "{\"kind\":\"accepted\",\"id\":"
                    + JsonSerializer.Serialize(requireText interrupted "id")
                    + ",\"session\":\"s\",\"input\":\"escape-stop\",\"sequence\":6}"
                )


            let shortWait () =
                let deadline = DateTime.UtcNow.AddMilliseconds 150.

                while DateTime.UtcNow < deadline do
                    pump false

            write "\u0010files\r"
            let! browser = nextWorkRequest ()
            Expect.equal (requireText browser "kind") "workspace" "Files opens while work is active"
            Expect.equal (requireText browser "operation") "list" "Files requests a directory listing"

            do!
                emit (
                    "{\"kind\":\"workspace\",\"operation\":\"list\",\"id\":"
                    + JsonSerializer.Serialize(requireText browser "id")
                    + ",\"items\":"
                    + (WorkspaceResponseFixtures.emptyDirectory repository).GetRawText()
                    + "}"
                )


            until
                (fun () -> screen.Contains "Path or name" && not ((screen.Rows |> hasComposerBorder)))
                "full-screen Files"

            write "\u0003"

            until
                (fun () ->
                    let rows = screen.Rows

                    (rows[rows.Length - 4].StartsWith("┃ ", StringComparison.Ordinal)
                     || rows[rows.Length - 4].StartsWith("┃· ", StringComparison.Ordinal))
                    && not (rows |> hasComposerBorder)
                    && not (screen.Contains "Path or name"))
                "Ctrl+C leaves Files"

            shortWait ()

            Expect.isFalse
                (requests.ToArray()
                 |> Array.exists (fun request -> requireText request "kind" = "control"))
                "Ctrl+C dismisses Files without cancelling background work"

            write "\u0003"
            let! cancelled = nextWorkRequest ()
            Expect.equal (requireText cancelled "kind") "control" "Ctrl+C sends a control while work is active"
            Expect.equal (requireText cancelled "control") "cancel" "Ctrl+C cancels"
            Expect.equal (requireText cancelled "session") "s" "cancel targets the admitted Session ID"

            do!
                emit (
                    "{\"kind\":\"accepted\",\"id\":"
                    + JsonSerializer.Serialize(requireText cancelled "id")
                    + ",\"session\":\"s\",\"input\":\"cancel-input\",\"sequence\":6}"
                )

            write "\u0010new session\r"
            shortWait ()
            write "first draft\r"
            let! refused = nextWorkRequest ()
            Expect.equal (requireText refused "kind") "message" "new conversation first admission"
            Expect.isFalse (requireText refused "session" = selected) "new conversation has a fresh selector"
            write "second draft\r"
            shortWait ()
            Expect.isTrue requests.IsEmpty "message waits for the creation receipt"

            do!
                emit (
                    "{\"kind\":\"problem\",\"id\":"
                    + JsonSerializer.Serialize(requireText refused "id")
                    + ",\"text\":\"creation refused\"}"
                )

            until (fun () -> screen.Contains "creation refused") "creation refusal"
            shortWait ()
            write "\r"
            let! secondRetry = nextWorkRequest ()
            Expect.equal (requireText secondRetry "text") "second draft" "newer queued message remains its own draft"
            Expect.equal (requireText secondRetry "workdir") repository "rejected selector retains its directory"
            write "\u0010warnings\r"

            until
                (fun () -> screen.Contains "Restore recovered message" && screen.Contains "first draft")
                "separate recovered first draft"

            clickTextButton "Restore recovered message"
            until (fun () -> screen.Contains "Recovered message restored") "first message restored separately"
            write "\u0003"

            until
                (fun () ->
                    let rows = screen.Rows
                    rows[rows.Length - 4].Contains "first draft")
                "restored first draft in composer"

            write "\r"
            shortWait ()
            Expect.isTrue requests.IsEmpty "restored first draft waits behind the new creation observation"
            write "\u0004"
            shortWait ()
            Expect.isNone exitStatus "the client waits for both message admissions before exiting"

            do!
                emit (
                    "{\"kind\":\"accepted\",\"id\":"
                    + JsonSerializer.Serialize(requireText secondRetry "id")
                    + ",\"session\":\"retry-session\",\"input\":\"retry-input\",\"sequence\":3}"
                )

            let! firstRetry = nextWorkRequest ()
            Expect.equal (requireText firstRetry "text") "first draft" "recovered message sends as a distinct request"

            Expect.equal
                (requireText firstRetry "session_id")
                "retry-session"
                "recovered request follows admitted Session"

            do!
                emit (
                    "{\"kind\":\"accepted\",\"id\":"
                    + JsonSerializer.Serialize(requireText firstRetry "id")
                    + ",\"session\":\"retry-session\",\"input\":\"recovered-input\",\"sequence\":4}"
                )

            let deadline = DateTime.UtcNow.AddSeconds 8.

            while exitStatus.IsNone && DateTime.UtcNow < deadline do
                do! backend.FinishHistoryReads()
                pump true

            Expect.isSome exitStatus ("Ctrl+D exits the empty composer: " + tail ())
            Expect.equal exitStatus (Some 0) ("client exits cleanly: " + tail ())
            return Expect.isTrue (outputText().Contains("\u001b[?1049h")) "client enters the full-screen buffer"
        finally
            if pid > 0 && exitStatus.IsNone then
                Linux.kill (pid, 9) |> ignore
                let mutable status = 0
                Linux.waitpid (pid, &status, 0) |> ignore

            if master >= 0 then
                Linux.close master |> ignore

            if Directory.Exists data then
                Directory.Delete(data, true)
    }

let private runKeyboardWorkflow () =
    task {
        let repository = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "../.."))

        let data =
            Path.Combine(Path.GetTempPath(), "galatea-pty-workflow-" + Guid.NewGuid().ToString("N"))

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
                [ "PATH", helperDirectory + ":" + inheritedPath
                  "WSL_DISTRO_NAME", ""
                  "WSL_INTEROP", ""
                  "WAYLAND_DISPLAY", "galatea-test"
                  "DISPLAY", ""
                  "GALATEA_TEST_CLIPBOARD", clipboard ]

        let mutable master = -1
        let mutable pid = 0
        let mutable exitStatus: int option = None

        try
            use backend = new PtyBackend(agent)
            let childPid, masterFd = startClient repository agent environment
            pid <- childPid
            master <- masterFd
            let requests = backend.Requests
            let readerErrors = backend.Errors
            use output = new MemoryStream()
            use screen = new PtyScreen()

            let outputText () =
                Encoding.UTF8.GetString(output.ToArray())

            let tail () =
                let value = outputText ()
                value.Substring(max 0 (value.Length - 3000))

            let write (text: string) =
                let bytes = Encoding.UTF8.GetBytes text
                let written = Linux.write (master, bytes, nativeint bytes.Length)
                Expect.equal written (nativeint bytes.Length) "PTY accepted keyboard input"

            let buttonStyle (label: string) =
                let token = "[" + label + "]"
                let rows = screen.Rows

                let row =
                    rows
                    |> Array.tryFindIndex (fun line -> line.Contains(token, StringComparison.Ordinal))
                    |> Option.defaultWith (fun () ->
                        failtestf "Missing %s. Screen:\n%s" token (String.Join("\n", rows)))

                let column = rows[row].IndexOf(token, StringComparison.Ordinal) + 1
                let cell = screen.Cell(column, row)
                cell.Foreground, cell.Background, cell.Attributes

            let mutable cursorSearch = 0

            let pump allowExit =
                let mutable descriptor = PollDescriptor(master)
                let ready = Linux.poll (&descriptor, 1n, 20)

                if ready > 0 && descriptor.returned &&& 1s <> 0s then
                    let chunk = Array.zeroCreate<byte> 65536
                    let count = int (Linux.read (master, chunk, nativeint chunk.Length))

                    if count > 0 then
                        output.Write(chunk, 0, count)
                        screen.Write(chunk, count)
                        let rendered = outputText ()
                        let query = rendered.IndexOf("\u001b[6n", cursorSearch, StringComparison.Ordinal)

                        if query >= 0 then
                            write "\u001b[1;1R"
                            cursorSearch <- query + 4

                if exitStatus.IsNone then
                    let mutable status = 0
                    let found = Linux.waitpid (pid, &status, 1)

                    if found = pid then
                        exitStatus <- Some status

                if not allowExit && exitStatus.IsSome then
                    failtestf "client exited %A: %s" exitStatus (tail ())

            let until condition description =
                let deadline = DateTime.UtcNow.AddSeconds 8.

                while not (condition ()) do
                    if DateTime.UtcNow > deadline then
                        failtestf "timeout: %s. Screen:\n%s" description (String.Join("\n", screen.Rows))

                    pump false

            let untilStable condition duration description =
                let deadline = DateTime.UtcNow.AddSeconds 8.
                let mutable stableSince = None

                while stableSince
                      |> Option.exists (fun since -> DateTime.UtcNow - since >= duration)
                      |> not do
                    if DateTime.UtcNow > deadline then
                        failtestf "timeout: %s. Screen:\n%s" description (String.Join("\n", screen.Rows))

                    if condition () then
                        if stableSince.IsNone then
                            stableSince <- Some DateTime.UtcNow
                    else
                        stableSince <- None

                    pump false

            let clickTextButton button label =
                clickStableText screen (fun () -> pump false) write button label

            let settle () =
                let deadline = DateTime.UtcNow.AddMilliseconds 250.

                while DateTime.UtcNow < deadline do
                    pump false

            let nextRequest description =
                until (fun () -> not requests.IsEmpty || not readerErrors.IsEmpty) (description + " protocol request")

                match readerErrors.TryDequeue() with
                | true, error -> failtestf "HTTP backend failed: %s" error
                | _ -> ()

                match requests.TryDequeue() with
                | true, request -> request
                | _ -> failtest "HTTP backend ended without request"

            let emit packet = task { return! backend.Emit packet }

            let send notification = Protocol.encode notification |> emit

            let respond kind id json =
                task {
                    use document = JsonDocument.Parse(json: string)

                    let notification =
                        if kind = "workspace" then
                            WorkspaceResponseFixtures.forRequest id None document.RootElement
                        else
                            (if kind = "history" then
                                 HistoryResponseFixtures.notification (id, document.RootElement)
                             else
                                 QueryResponseFixtures.notification (kind, id, document.RootElement))

                    return! send notification
                }

            let settings =
                SettingsFixtures.json
                    """{"version":"v1","effective":{"kind":"stub","model":"fake"},"saved":{"kind":"stub","model":"fake"},"model_choices":["fake","custom-model"],"reasoning_choices":[],"local":{}}"""

            let mutable sessionsResponse = ""

            let text name (request: JsonElement) =
                match request.TryGetProperty(name: string) with
                | true, value when value.ValueKind = JsonValueKind.String ->
                    value.GetString() |> Option.ofObj |> Option.defaultValue ""
                | _ -> ""

            let expectRequest =
                let rec expectRequest description matches =
                    task {
                        let request = nextRequest description

                        if matches request then
                            return request
                        else
                            match text "kind" request with
                            | "settings" when text "operation" request = "get" ->
                                do! respond "settings" (text "id" request) settings
                                return! expectRequest description matches
                            | "history" ->
                                do! respond "history" (text "id" request) """{"entries":[]}"""
                                return! expectRequest description matches
                            | "sessions" when sessionsResponse <> "" ->
                                do! respond "sessions" (text "id" request) sessionsResponse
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

            until (fun () -> screen.Contains "Ctrl+P commands" && screen.Contains "Shared") "initial render"
            let startupRows = screen.Rows

            let startupComposerY =
                startupRows |> Array.findIndex (fun row -> row.StartsWith("┃ "))

            let rule = String.replicate 90 "─"

            Expect.isTrue
                (startupRows[startupComposerY - 1].StartsWith("─"))
                "unknown PTY background keeps horizon rule"

            Expect.equal startupRows[startupComposerY + 1] rule "unknown PTY background gets a bottom input rule"
            Expect.stringContains startupRows[22] "Ctrl+P commands" "PTY idle footer keeps command discovery"
            Expect.isTrue (String.IsNullOrWhiteSpace startupRows[23]) "PTY idle footer has an outer blank row"
            let! startupSettings = expectRequest "startup settings" (fun request -> text "kind" request = "settings")
            do! respond "settings" (text "id" startupSettings) settings
            write "\u0010new session\r"
            settle ()
            write "\u0010model\r"

            let! modelQuery =
                expectRequest "model settings" (fun request ->
                    text "kind" request = "settings"
                    && text "operation" request = "get"
                    && not (fst (request.TryGetProperty "workdir")))

            until (fun () -> screen.Contains "Current model:" && screen.Contains "Candidate:") "model loading"
            Expect.isFalse (screen.Contains "custom-model") "choices wait for the settings response"
            do! respond "settings" (text "id" modelQuery) settings
            until (fun () -> screen.Contains "custom-model") "model choices"

            for _ in 1..2 do
                write "\t"
                pump false

            write "\u001b[B"
            pump false
            write "\r"
            until (fun () -> screen.Contains "Candidate: custom-model") "model choice"

            for _ in 1..3 do
                write "\t"
                pump false

            write "\r"
            write "\u001b"
            settle ()
            write "\u0010files\r"

            let! files =
                expectRequest "draft workspace list" (fun request ->
                    text "kind" request = "workspace" && text "operation" request = "list")


            do!
                respond
                    "workspace"
                    (text "id" files)
                    ((WorkspaceResponseFixtures.emptyDirectory (text "workdir" files)).GetRawText())

            until (fun () -> screen.Contains "Options") "Files panel"
            Expect.isFalse (screen.Contains "Use directory") "Files hides directory binding until Options opens"
            Expect.isFalse (screen.Contains "Show ignored") "Files hides ignored-file control"
            Expect.isFalse (screen.Contains "Create directory") "Files hides directory creation"
            Expect.isFalse (screen.Contains "Diff:") "Files has no Git comparison control"
            write "\u001b[F"
            settle ()
            write "\u007f"
            settle ()
            write workspace
            until (fun () -> screen.Contains "galatea-pty-workflow-") "directory entered"

            for _ in 1..2 do
                write "\t"
                pump false

            write "\r"
            until (fun () -> screen.Contains "Use directory") "Files options"

            for _ in 1..5 do
                write "\t"
                pump false

            write "\r"
            write "\u001b"
            settle ()
            write "@note\r"

            let! search =
                expectRequest "reference search" (fun request ->
                    text "kind" request = "workspace" && text "operation" request = "search")


            let searchBody =
                HostJson.serialize
                    {| complete = true
                       skipped_excluded = 0
                       skipped_links = 0
                       skipped_binary = 0
                       skipped_oversized = 0
                       hits =
                        [| {| path = referenceFile
                              preview = "workspace reference"
                              kind = "File"
                              line = (None: int option)
                              column = (None: int option)
                              preview_truncated = false |} |]
                       continuation = "" |}

            do! respond "workspace" (text "id" search) searchBody

            until
                (fun () -> screen.Contains("› " + referenceFile.Substring(0, min 24 referenceFile.Length)))
                "reference result"

            write "\u001b[B"
            pump false
            write "\r"

            let! capture =
                expectRequest "reference capture" (fun request ->
                    text "kind" request = "workspace" && text "operation" request = "capture")

            Expect.equal (text "path" capture) referenceFile "keyboard chose the reference"

            let captureBody =
                (WorkspaceResponseFixtures.captureFile "capture-pty" referenceFile "workspace reference").GetRawText()

            do! respond "workspace" (text "id" capture) captureBody
            until (fun () -> screen.Contains "References (1)") "captured reference"
            settle ()
            write "review this note\r"
            let! first = expectRequest "first message" (fun request -> text "kind" request = "message")
            Expect.equal (text "text" first) "review this note" "message text"
            Expect.equal (text "model" first) "custom-model" "chosen model applies to first message"
            Expect.equal (text "workdir" first) workspace "chosen directory applies to first message"

            let captures =
                first.GetProperty("captures").EnumerateArray()
                |> Seq.map _.GetString()
                |> Seq.toList

            Expect.equal captures [ "capture-pty" ] "retained reference travels by token"
            let selector = text "session" first
            do! send (Notification.Accepted(text "id" first, "workflow-session", "first-input", 1L))

            let snapshot =
                { session = "workflow-session"
                  selector = selector
                  title = None
                  preview = ""
                  parent = None
                  state = SessionRunState.Idle
                  goal = None
                  binding =
                    { model = "custom-model"
                      reasoning_effort = None
                      workdir = workspace
                      tools = [] }
                  question = None
                  budget_owner = "workflow-session"
                  budget_limit = None
                  balance = None
                  instance = "00112233445566778899aabbccddeeff"
                  revision = 0L
                  history_position = 0L
                  path_position = 0L
                  active_calls = []
                  tokens_charged = 0L
                  blocked_calls = []
                  running_calls = 0
                  context =
                    { estimated_tokens = None
                      window_tokens = 10000L } }

            do! send (Notification.Session snapshot)

            do! send (Notification.Reply("workflow-session", "reply-call", 2L, "reply selection marker", None))

            until (fun () -> screen.Contains "reply selection marker") "visible reply"
            write "\u0010search\r"
            settle ()
            write "selection\r"

            let! history =
                expectRequest "conversation search" (fun request ->
                    text "kind" request = "history" && text "query" request = "selection")

            Expect.equal (text "session_id" history) "workflow-session" "search targets current conversation"

            do!
                respond
                    "history"
                    (text "id" history)
                    """{"entries":[{"id":"call:reply-call","label":"Agent","text":"reply selection marker"}]}"""

            until (fun () -> screen.Contains "Agent · reply selection marker") "visible search hit"
            Expect.isTrue (screen.Contains "Find in conversation") "search picker is visible before dismissal"
            write "\u001b"

            untilStable
                (fun () -> not (screen.Contains "Find in conversation"))
                (TimeSpan.FromMilliseconds 250.)
                "search dismissed"

            write "\u0010copy\r"

            let! copyRead =
                expectRequest "copy retained reply" (fun request ->
                    text "kind" request = "history" && text "view" request = "record_text")

            Expect.equal (text "session_id" copyRead) "workflow-session" "copy reads current reply"
            Expect.equal (text "field" copyRead) "text" "copy requests exact reply bytes"

            do!
                respond
                    "history"
                    (text "id" copyRead)
                    """{"entry":"call:reply-call","field":"text","range_start":0,"range_end":22,"total_bytes":22,"complete":true,"text":"reply selection marker"}"""


            until
                (fun () -> File.Exists clipboard && File.ReadAllText clipboard = "reply selection marker")
                "fake clipboard captured complete reply"

            Expect.equal (File.ReadAllText clipboard) "reply selection marker" "fake clipboard receives exact reply"
            write "\u0010changes\r"

            let! changes =
                expectRequest "Git changes" (fun request ->
                    text "kind" request = "workspace" && text "operation" request = "git_status")


            let changesBody =
                HostJson.serialize
                    {| repository = workspace
                       complete = true
                       source_version = "status-v1"
                       total_entries = 1
                       entries =
                        [| {| path = referenceFile
                              index = " "
                              worktree = "M"
                              untracked = false
                              conflicted = false
                              renamed_from = (None: string option) |} |]
                       cursor = "" |}

            do! respond "workspace" (text "id" changes) changesBody
            until (fun () -> screen.Contains "M /tm") "changed file"
            Expect.isTrue (screen.Contains "Diff:") "Changes exposes its comparison control"
            Expect.isTrue (screen.Contains "Refresh") "Changes keeps its direct refresh action"
            Expect.isFalse (screen.Contains "Path or name") "Changes has no file search field"
            Expect.isFalse (screen.Contains "Show ignored") "Changes omits file-only options"

            for _ in 1..4 do
                write "\t"
                settle ()

            write "\r"

            let! diff =
                expectRequest "Git diff" (fun request ->
                    text "kind" request = "workspace" && text "operation" request = "git_diff")

            Expect.equal (text "path" diff) referenceFile "diff targets selected file"
            let diffText = "diff --git a/note.txt b/note.txt\n+workflow diff marker\n"
            let diffLength = Encoding.UTF8.GetByteCount diffText

            let diffBody =
                HostJson.serialize
                    {| path = referenceFile
                       repository = workspace
                       comparison = "index to working tree"
                       diff = diffText
                       range_start = 0
                       range_end = diffLength
                       total_bytes = diffLength
                       source_version = "git-version-pty"
                       complete = true |}

            do! respond "workspace" (text "id" diff) diffBody
            until (fun () -> screen.Contains "workflow diff marker") "visible Git diff"
            write "\u001b"
            until (fun () -> not (screen.Contains "workflow diff marker")) "diff reader dismissed"
            write "\u001b"
            settle ()

            until
                (fun () ->
                    screen.Cursor
                    |> Option.exists (fun struct (_, row) -> screen.Rows[row].Contains('┃')))
                "composer cursor after dismissing the diff"

            write "@note\r"

            let! secondSearch =
                expectRequest "second reference search" (fun request ->
                    text "kind" request = "workspace" && text "operation" request = "search")

            do! respond "workspace" (text "id" secondSearch) searchBody
            settle ()
            write "\u001b[B"
            pump false
            write "\r"

            let! secondCapture =
                expectRequest "second reference capture" (fun request ->
                    text "kind" request = "workspace" && text "operation" request = "capture")

            do! respond "workspace" (text "id" secondCapture) captureBody
            settle ()
            write "\u001b[Z"
            pump false
            write "\r"
            until (fun () -> screen.Contains "1 retained reference") "references panel"
            write "\t"
            settle ()
            write "\r"
            until (fun () -> screen.Contains "workspace reference") "captured reference reader"
            until (fun () -> screen.Contains "Remove reference") "reference actions"

            for _ in 1..2 do
                write "\t"
                settle ()

            write "\r"

            until
                (fun () ->
                    not (screen.Contains "Remove reference")
                    && not (screen.Contains "References (1)"))
                "reference removed"

            let child =
                { snapshot with
                    session = "child-id"
                    selector = "child"
                    title = Some "Child analysis"
                    parent = Some "workflow-session" }

            do! send (Notification.Session child)
            write "\u0010sessions\r"
            let! sessionList = expectRequest "session list" (fun request -> text "kind" request = "sessions")

            let sessionsBody =
                SessionPage.encode
                    { entries =
                        [ { snapshot =
                              { snapshot with
                                  title = Some "Root analysis"
                                  revision = 1L }
                            activity = "Idle"
                            priority = 2L
                            last_activity = 2L }
                          { snapshot = { child with revision = 1L }
                            activity = "Idle"
                            priority = 2L
                            last_activity = 3L } ]
                      cursor = None }
                |> fun page -> page.ToJsonString()

            sessionsResponse <- sessionsBody
            do! respond "sessions" (text "id" sessionList) sessionsBody
            until (fun () -> screen.Contains "Show children") "collapsed child conversation"

            let disclosureFocused () =
                let target = buttonStyle "Show children"
                target <> buttonStyle "Search" && target <> buttonStyle "New session"

            let mutable steps = 0

            while not (disclosureFocused ()) && steps < 20 do
                write "\t"
                settle ()
                steps <- steps + 1

            Expect.isTrue (disclosureFocused ()) "keyboard focus reaches the child disclosure"
            write "\r"
            until (fun () -> screen.Contains "╰─") "explicitly revealed child conversation"
            write "\u001b[Z"
            settle ()
            write "\u001b[B"
            pump false
            write "\r"

            let! childHistory =
                expectRequest "child history" (fun request ->
                    text "kind" request = "history" && text "session_id" request = "child-id")

            do! respond "history" (text "id" childHistory) """{"entries":[]}"""
            settle ()

            let call =
                { session = "child-id"
                  call = "tool-call"
                  target = (CallTargetView.Tool "demo.inspect")
                  state = CallRunState.Running
                  sequence = 4L

                  arguments = Some "inspection argument marker"
                  result = None
                  summary = None
                  approval = None
                  problem = None }

            do! send (Notification.Call call)
            until (fun () -> screen.Contains "demo.inspect") "visible child tool"
            write "\u001b[Z"
            settle ()
            write "\r"

            let! toolDetail =
                expectRequest "tool detail" (fun request ->
                    text "kind" request = "history" && text "record" request = "tool-call")


            do!
                respond
                    "history"
                    (text "id" toolDetail)
                    """{"entries":[{"id":"call:tool-call","kind":"tool","label":"demo.inspect","text":"inspection argument marker","state":"running","call":"tool-call","sequence":4,"record":"call:tool-call","arguments":"inspection argument marker"}]}"""

            until (fun () -> screen.Contains "No output is available yet.") "ordinary tool outcome"
            Expect.isFalse (screen.Contains "inspection argument marker") "ordinary expansion omits argument detail"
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
            let! settingsQuery = expectRequest "session settings" (fun request -> text "kind" request = "settings")
            do! respond "settings" (text "id" settingsQuery) settings
            settle ()

            let interfaceFocused () =
                let target = buttonStyle "Interface"

                target <> buttonStyle "Current Session"
                && target <> buttonStyle "New Session defaults"

            let mutable settingsSteps = 0

            while not (interfaceFocused ()) && settingsSteps < 12 do
                write "\t"
                settle ()
                settingsSteps <- settingsSteps + 1

            Expect.isTrue (interfaceFocused ()) "keyboard focus reaches Interface settings"
            write "\r"
            until (fun () -> screen.Contains "Symbols: Unicode") "interface preferences"
            clickTextButton 0 "Symbols: Unicode"
            until (fun () -> screen.Contains "Symbols: Simple") "simple symbols in the preference draft"
            clickTextButton 0 "Apply preferences"
            let preferencesPath = Path.Combine(agent, "tui.json")
            until (fun () -> File.Exists preferencesPath) "saved preferences"
            use preferences = JsonDocument.Parse(File.ReadAllText preferencesPath)

            Expect.isTrue
                (preferences.RootElement.GetProperty("simple_symbols").GetBoolean())
                "interface saves the symbol preference"

            write "\u001b"
            settle ()
            write "\u001b"
            settle ()
            until (fun () -> not (screen.Contains "Symbols: Simple")) "Settings returns to the conversation"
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
            until (fun () -> screen.Contains "Shell · local") "Shell composer stays visible"
            write "\u001b"
            settle ()

            let! shellShare =
                expectRequest "local command share" (fun request ->
                    text "kind" request = "message"
                    && request.GetProperty("context_only").GetBoolean())

            Expect.equal (text "session_id" shellShare) "child-id" "shell output shares with the selected child"
            write "\u0004"
            settle ()
            Expect.isNone exitStatus "the client waits for shell-share admission before exiting"
            do! send (Notification.Accepted(text "id" shellShare, "child-id", "shell-input", 5L))
            let deadline = DateTime.UtcNow.AddSeconds 8.

            while exitStatus.IsNone && DateTime.UtcNow < deadline do
                do! backend.FinishHistoryReads()
                pump true

            return Expect.equal exitStatus (Some 0) ("PTY workflow exits cleanly: " + tail ())
        finally
            if pid > 0 && exitStatus.IsNone then
                Linux.kill (pid, 9) |> ignore
                let mutable status = 0
                Linux.waitpid (pid, &status, 0) |> ignore

            if master >= 0 then
                Linux.close master |> ignore

            if Directory.Exists data then
                Directory.Delete(data, true)
    }

let tests =
    testList
        "terminal PTY"
        [ testList
              "integration"
              [ testCaseTask "real client preserves input across streaming, resize, and creation refusal"
                <| fun () ->
                    task {
                        if not (OperatingSystem.IsLinux()) then
                            skiptest "Linux PTY required"

                        do! run ()
                    }
                testCaseTask "one interactive workflow runs in a real PTY"
                <| fun () ->
                    task {
                        if not (OperatingSystem.IsLinux()) then
                            skiptest "Linux PTY required"

                        do! runKeyboardWorkflow ()
                    } ] ]
