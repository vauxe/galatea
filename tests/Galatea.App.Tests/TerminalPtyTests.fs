module Galatea.App.TerminalPtyTests

open System
open System.Collections
open System.Collections.Concurrent
open System.IO
open System.Net.Sockets
open System.Runtime.InteropServices
open System.Text
open System.Text.Json
open System.Threading.Tasks
open Expecto
open Galatea.App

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

let private startClient repository dataDirectory =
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
                        |> Map.add "XDG_DATA_HOME" dataDirectory
                        |> Map.add "TERM" "xterm-256color"
                        |> Map.toList
                        |> List.map (fun (key, value) -> key + "=" + value)

                    use arguments =
                        new CStringVector([ "dotnet"; typeof<HostConfiguration>.Assembly.Location ])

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

let private requireText (item: JsonElement) (key: string) = item.GetProperty(key).GetString()

let private run () =
    let repository = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "../.."))

    let data =
        Path.Combine(Path.GetTempPath(), "galatea-tui-pty-" + Guid.NewGuid().ToString("N"))

    let agent = Path.Combine(data, "galatea")
    Directory.CreateDirectory agent |> ignore

    let listener =
        new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

    let mutable master = -1
    let mutable pid = 0
    let mutable exitStatus: int option = None

    try
        listener.Bind(UnixDomainSocketEndPoint(Path.Combine(agent, "clients.socket")))
        listener.Listen 1
        let childPid, masterFd = startClient repository data
        pid <- childPid
        master <- masterFd

        use peer =
            listener.AcceptAsync().WaitAsync(TimeSpan.FromSeconds 10.).GetAwaiter().GetResult()

        use stream = new NetworkStream(peer, false)
        let requests = ConcurrentQueue<JsonElement>()
        let readerErrors = ConcurrentQueue<string>()

        let reading =
            Task.Run(fun () ->
                try
                    use reader = new StreamReader(stream, Encoding.UTF8, false, 4096, true)
                    let mutable keepReading = true

                    while keepReading do
                        match reader.ReadLine() with
                        | null -> keepReading <- false
                        | line ->
                            use document = JsonDocument.Parse line
                            requests.Enqueue(document.RootElement.Clone())
                with error ->
                    readerErrors.Enqueue(error.ToString()))

        use output = new MemoryStream()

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
                    let rendered = outputText ()
                    let query = rendered.IndexOf("\u001b[6n", cursorSearch, StringComparison.Ordinal)

                    if query >= 0 then
                        write "\u001b[1;1R"
                        cursorSearch <- query + 4

            pollChild ()

            if not allowExit && exitStatus.IsSome then
                failtestf "client exited %A: %s" exitStatus (tail ())

        let until condition description =
            let deadline = DateTime.UtcNow.AddSeconds 8.

            while not (condition ()) do
                if DateTime.UtcNow > deadline then
                    failtestf "timeout: %s: %s" description (tail ())

                pump false

        let nextRequest () =
            until (fun () -> not requests.IsEmpty || not readerErrors.IsEmpty) "request"

            match readerErrors.TryDequeue() with
            | true, error -> failtestf "socket reader failed: %s" error
            | _ -> ()

            match requests.TryDequeue() with
            | true, request -> request
            | _ -> failtest "socket reader ended without request"

        let emit packet =
            let bytes = Encoding.UTF8.GetBytes(packet + "\n")
            stream.Write(bytes)
            stream.Flush()

        let handshake = nextRequest ()
        Expect.equal (requireText handshake "kind") "initialize" "client initializes the local connection"

        emit (
            "{\"kind\":\"ready\",\"id\":"
            + JsonSerializer.Serialize(requireText handshake "id")
            + ",\"items\":[]}"
        )

        until (fun () -> outputText().Contains("new session")) "initial render"
        write "hello\r"
        let first = nextRequest ()
        Expect.equal (requireText first "kind") "message" "first submission"
        Expect.equal (requireText first "text") "hello" "first message text"
        let selected = requireText first "session"

        emit (
            "{\"kind\":\"accepted\",\"id\":"
            + JsonSerializer.Serialize(requireText first "id")
            + ",\"session\":\"s\",\"input\":\"i\",\"sequence\":1}"
        )

        emit (
            "{\"kind\":\"session\",\"session\":\"s\",\"selector\":"
            + JsonSerializer.Serialize(selected)
            + ",\"parent\":null,\"state\":\"working\",\"goal\":null,\"binding\":{\"model\":\"fake\",\"reasoning_effort\":null,\"workdir\":"
            + JsonSerializer.Serialize(repository)
            + ",\"tools\":[],\"read_scope\":[],\"write_scope\":[]},\"balance\":null,\"tokens_charged\":0,\"blocked_calls\":[],\"running_calls\":1,\"context\":{\"estimated_tokens\":10,\"window_tokens\":1000}}"
        )

        emit
            "{\"kind\":\"call\",\"session\":\"s\",\"call\":\"turn\",\"target\":\"model\",\"state\":\"running\",\"sequence\":2,\"attempt\":\"a\",\"arguments\":null,\"result\":null,\"problem\":null,\"retry_at\":null}"

        until (fun () -> outputText().Contains("10/1000 context")) "session snapshot"
        let draft = "中文草稿\nsecond line"
        write ("\u001b[200~" + draft + "\u001b[201~")

        emit
            "{\"kind\":\"delta\",\"session\":\"s\",\"turn\":\"turn\",\"attempt\":\"a\",\"content_kind\":\"text\",\"text\":\"stream-visible\"}"

        until (fun () -> outputText().Contains("stream-visible")) "stream while editing"
        Expect.isTrue requests.IsEmpty "pasted newline did not submit a message"

        emit
            "{\"kind\":\"reply\",\"session\":\"s\",\"call\":\"reply\",\"sequence\":3,\"text\":\"committed-answer\",\"turn\":\"turn\",\"attempt\":\"a\"}"

        until (fun () -> outputText().Contains("committed-answer")) "committed reply"
        let mutable resized = WindowSize(18us, 60us)
        checkedCall "resize PTY" (Linux.ioctl (master, 0x5414n, &resized))
        checkedCall "SIGWINCH" (Linux.kill (pid, 28))
        write "\r"
        let submitted = nextRequest ()
        Expect.equal (requireText submitted "text") draft "multiline paste survives output and resize"
        let expected = "abcdefghijklmnopqrstuvwxyz0123456789"

        for index, character in expected |> Seq.indexed do
            write (string character)

            emit (
                $"{{\"kind\":\"reply\",\"session\":\"background\",\"call\":\"r{index}\",\"sequence\":{4 + index},\"text\":\"background-{index}\"}}"
            )

            pump false

        until (fun () -> outputText().Contains("background-35")) "concurrent replies"
        write "\r"
        let typed = nextRequest ()
        Expect.equal (requireText typed "text") expected "no input lost while output enters scrollback"
        write "\u001b"
        let cancelled = nextRequest ()
        Expect.equal (requireText cancelled "kind") "control" "Escape sends a control"
        Expect.equal (requireText cancelled "control") "cancel" "Escape cancels"
        Expect.equal (requireText cancelled "session") selected "cancel targets the selected Session"
        write ($"/new rejected {repository}\r")
        until (fun () -> outputText().Contains("New session: rejected")) "new selector"
        write "first draft\r"
        let refused = nextRequest ()
        write "second draft\r"

        let shortWait () =
            let deadline = DateTime.UtcNow.AddMilliseconds 150.

            while DateTime.UtcNow < deadline do
                pump false

        shortWait ()
        Expect.isTrue requests.IsEmpty "message waits for the creation receipt"

        emit (
            "{\"kind\":\"problem\",\"id\":"
            + JsonSerializer.Serialize(requireText refused "id")
            + ",\"text\":\"creation refused\"}"
        )

        until (fun () -> outputText().Contains("creation refused")) "creation refusal"
        shortWait ()
        write "\r"
        let retry = nextRequest ()
        Expect.equal (requireText retry "text") "first draft\nsecond draft" "rejected and queued drafts restored"
        Expect.equal (requireText retry "workdir") repository "rejected selector retains its directory"
        write "\u0003"
        let deadline = DateTime.UtcNow.AddSeconds 8.

        while exitStatus.IsNone && DateTime.UtcNow < deadline do
            pump true

        Expect.isSome exitStatus ("Ctrl+C exits the client: " + tail ())
        Expect.equal exitStatus (Some 0) ("client exits cleanly: " + tail ())
        Expect.isFalse (outputText().Contains("\u001b[?1049h")) "client keeps normal terminal buffer"
        reading.Wait(TimeSpan.FromMilliseconds 100.) |> ignore
    finally
        if pid > 0 && exitStatus.IsNone then
            Linux.kill (pid, 9) |> ignore
            let mutable status = 0
            Linux.waitpid (pid, &status, 0) |> ignore

        if master >= 0 then
            Linux.close master |> ignore

        listener.Dispose()

        if Directory.Exists data then
            Directory.Delete(data, true)

let tests =
    testList
        "terminal PTY"
        [ testList
              "integration"
              [ testCase "real client preserves input across streaming, resize, and creation refusal"
                <| fun _ ->
                    if not (OperatingSystem.IsLinux()) then
                        skiptest "Linux PTY required"

                    run () ] ]
