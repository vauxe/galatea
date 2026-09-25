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
open Galatea.App.TerminalInteractionTests
open Galatea.Protocol
open Hex1b
open Hex1b.Automation
open Hex1b.Theming

/// Reconstruct PTY output; raw ANSI diffs do not contain complete visible lines.
type private PtyScreen() =
    let output = new Hex1bAppWorkloadAdapter()

    let terminal =
        new Hex1bTerminal(Hex1bTerminalOptions(WorkloadAdapter = output, Width = 90, Height = 24))

    member _.Write(bytes: byte[], count: int) = output.Write(bytes.AsMemory(0, count))
    member _.Resize(width, height) = terminal.Resize(width, height)

    member _.Contains(text: string) =
        use snapshot = terminal.CreateSnapshot()
        Hex1bTerminalRegionExtensions.ContainsText(snapshot, text)

    member _.Rows =
        use snapshot = terminal.CreateSnapshot()
        snapshot.GetScreenText().Split('\n')

    member _.Cell(x, y) =
        use snapshot = terminal.CreateSnapshot()
        snapshot.GetCell(x, y)

    interface IDisposable with
        member _.Dispose() = terminal.Dispose()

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

let private startClient repository dataDirectory (environmentOverrides: Map<string, string>) =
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
                        |> fun inherited ->
                            environmentOverrides
                            |> Map.fold (fun values key value -> Map.add key value values) inherited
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
        let childPid, masterFd = startClient repository data Map.empty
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

        let rec nextWorkRequest () =
            let request = nextRequest ()

            match requireText request "kind" with
            | "settings" ->
                emit (
                    "{\"kind\":\"settings\",\"id\":"
                    + JsonSerializer.Serialize(requireText request "id")
                    + ",\"items\":{\"effective\":{\"kind\":\"stub\",\"model\":\"fake\",\"reasoning_effort\":null},\"saved\":{\"kind\":\"stub\",\"model\":\"fake\"}}}"
                )

                nextWorkRequest ()
            | "recall" ->
                emit (
                    "{\"kind\":\"recall\",\"id\":"
                    + JsonSerializer.Serialize(requireText request "id")
                    + ",\"items\":{\"entries\":[],\"cursor\":null}}"
                )

                nextWorkRequest ()
            | _ -> request

        let handshake = nextRequest ()
        Expect.equal (requireText handshake "kind") "initialize" "client initializes the local connection"

        emit (
            "{\"kind\":\"ready\",\"id\":"
            + JsonSerializer.Serialize(requireText handshake "id")
            + ",\"items\":[]}"
        )

        until (fun () -> screen.Contains "Describe what you want to do." && screen.Contains "Idle") "initial render"
        let initialRows = screen.Rows
        let initialStatus = initialRows |> Array.findBack (String.IsNullOrWhiteSpace >> not)
        Expect.isGreaterThan backgroundSearch 0 "the real console adapter queried its host background"
        Expect.isFalse (screen.Contains "New session") "the draft has no placeholder session title"
        Expect.isTrue (String.IsNullOrWhiteSpace initialRows[0]) "there is no top heading"
        Expect.stringContains initialStatus "Idle" "PTY bottom row shows draft state"
        Expect.stringContains initialStatus repository "PTY bottom row shows the working directory"
        let statusY = initialRows |> Array.findIndex (fun row -> row.Contains "Idle")
        let statusX = initialRows[statusY].IndexOf("Idle")
        Expect.equal statusY 23 "the single status row is the last terminal row"
        Expect.equal (screen.Cell(statusX, statusY)).Background (Nullable()) "status leaves the host background visible"
        Expect.isTrue (screen.Contains "Galatea") "PTY startup welcome identifies Galatea"
        Expect.isTrue (screen.Contains "Describe what you want to do.") "PTY startup welcome invites typing"

        let welcomeY =
            initialRows
            |> Array.findIndex (fun row -> row.Contains "Describe what you want to do.")

        let welcomeX = initialRows[welcomeY].IndexOf("Describe")

        Expect.isTrue (welcomeY > 0 && welcomeY < 6) "welcome starts near the top of the conversation"
        Expect.isTrue (welcomeX > 0 && welcomeX < 6) "welcome has a small left margin"

        let welcomeCell = screen.Cell(welcomeX, welcomeY)

        Expect.equal welcomeCell.Background (Nullable()) "welcome text leaves background to the host"

        Expect.isTrue
            (welcomeCell.Foreground.HasValue && welcomeCell.Foreground.Value.R < 80uy)
            "a light host background produces dark welcome text"

        Expect.equal (screen.Cell(0, welcomeY)).Background (Nullable()) "empty space leaves background to the host"
        Expect.isTrue (screen.Contains "Enter to send") "PTY startup welcome names the send key"
        Expect.isFalse (screen.Contains "/sessions to resume") "PTY startup omits the old history hint"

        let frameY = initialRows |> Array.findIndex (fun row -> isComposerBorder row)

        let frameLeft = initialRows[frameY].IndexOf('╭')
        let frameRight = initialRows[frameY].LastIndexOf('╮')
        let frameBottomY = initialRows |> Array.findIndex (fun row -> row.Contains("╰"))
        Expect.isTrue (frameLeft >= 0 && frameRight > frameLeft) "PTY landing has a complete input frame"
        Expect.equal frameLeft 0 "PTY startup editor starts at the left edge"
        Expect.equal frameRight 89 "PTY startup editor spans the terminal width"
        Expect.equal frameBottomY 22 "PTY startup editor sits directly above status"
        Expect.isTrue (frameY > welcomeY) "startup editor follows the top welcome"
        Expect.isFalse (initialRows[22].Contains "Enter to send") "send hint is part of the welcome"
        write "hello\r"
        let first = nextWorkRequest ()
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
            + ",\"title\":\"Fix login\",\"parent\":null,\"state\":\"working\",\"goal\":null,\"binding\":{\"model\":\"fake\",\"reasoning_effort\":null,\"workdir\":"
            + JsonSerializer.Serialize(repository)
            + ",\"tools\":[],\"read_scope\":[],\"write_scope\":[]},\"balance\":null,\"tokens_charged\":0,\"blocked_calls\":[],\"running_calls\":1,\"context\":{\"estimated_tokens\":10,\"window_tokens\":1000}}"
        )

        emit
            "{\"kind\":\"call\",\"session\":\"s\",\"call\":\"turn\",\"target\":\"model\",\"state\":\"running\",\"sequence\":2,\"attempt\":\"a\",\"arguments\":null,\"result\":null,\"problem\":null,\"retry_at\":null}"

        let draft = "中文草稿\nsecond line"
        write ("\u001b[200~" + draft + "\u001b[201~")

        emit (
            "{\"kind\":\"delta\",\"session\":\"s\",\"turn\":\"turn\",\"attempt\":\"a\",\"content_kind\":\"text\",\"text\":"
            + JsonSerializer.Serialize(String.concat "\n" [ for n in 1..50 -> $"line-{n}" ] + "\nstream-visible")
            + "}"
        )

        until (fun () -> screen.Contains "stream-visible") "stream while editing"

        let activeRows = screen.Rows

        let activeFrameY = activeRows |> Array.findIndex (fun row -> isComposerBorder row)

        Expect.isFalse (screen.Contains "Describe what you want to do.") "accepted message hides welcome"
        let activeStatus = activeRows |> Array.findBack (String.IsNullOrWhiteSpace >> not)
        Expect.stringContains activeStatus "Fix login" "the actual Session title appears in the bottom status"
        Expect.stringContains activeStatus "fake" "wide status keeps the configured model"
        Expect.isGreaterThan activeFrameY 17 "accepted message keeps editor at bottom"
        Expect.equal (activeRows[activeFrameY].IndexOf('╭')) 0 "active editor starts at screen edge"
        Expect.equal (activeRows[activeFrameY].LastIndexOf('╮')) 89 "active editor spans screen width"

        Expect.equal
            (activeRows |> Array.findIndex (fun row -> row.Contains('╰')))
            frameBottomY
            "editor keeps its bottom position after the first message"

        write "\u001b[<64;5;5MX"

        until
            (fun () -> screen.Contains "second lineX" && not (screen.Contains "stream-visible"))
            "wheel up scrolls history while typing continues"

        // The jump control and wrapped draft can reduce the viewport after
        // scrolling up, so keep scrolling until the actual end is visible.
        write ("\u007f" + String.replicate 5 "\u001b[<65;5;5M" + "Y")

        until
            (fun () -> screen.Contains "second lineY" && screen.Contains "stream-visible")
            "wheel down returns to the reply while typing continues"

        write "\u007f"

        Expect.isFalse
            (requests.ToArray()
             |> Array.exists (fun request -> requireText request "kind" = "message"))
            "pasted newline did not submit a message"

        emit
            "{\"kind\":\"reply\",\"session\":\"s\",\"call\":\"reply\",\"sequence\":3,\"text\":\"committed-answer\",\"turn\":\"turn\",\"attempt\":\"a\"}"

        until (fun () -> screen.Contains "committed-answer") "committed reply"
        let mutable resized = WindowSize(18us, 40us)
        screen.Resize(40, 18)
        checkedCall "resize PTY" (Linux.ioctl (master, 0x5414n, &resized))
        checkedCall "SIGWINCH" (Linux.kill (pid, 28))
        let mutable narrowRows = [||]

        until
            (fun () ->
                let rows = screen.Rows

                let ready =
                    rows.Length >= 18
                    && rows[17].Contains "working"
                    && rows[16].StartsWith('╰')
                    && rows[16].LastIndexOf('╯') = 39

                if ready then
                    narrowRows <- rows

                ready)
            "narrow status"

        let narrowStatus = narrowRows |> Array.findBack (String.IsNullOrWhiteSpace >> not)
        Expect.isFalse (narrowRows[0].Contains "New session") "PTY narrow view has no placeholder heading"
        Expect.stringContains narrowStatus "working" "PTY narrow status keeps execution state"
        Expect.stringContains narrowStatus "Fix login" "narrow status retains the actual Session title when it fits"
        Expect.isFalse (narrowStatus.Contains "fake") "optional model gives room to state, directory, and title"

        Expect.equal
            (narrowRows |> Array.findIndex (fun row -> row.Contains('╰')))
            16
            "PTY narrow editor remains directly above status"

        write "\r"
        let submitted = nextWorkRequest ()
        Expect.equal (requireText submitted "text") draft "multiline paste survives output and resize"
        Expect.equal (requireText submitted "session_id") "s" "follow-up uses admitted Session ID"
        let expected = "abcdefghijklmnopqrstuvwxyz0123456789"

        for index, character in expected |> Seq.indexed do
            write (string character)

            emit (
                $"{{\"kind\":\"delta\",\"session\":\"s\",\"turn\":\"turn2\",\"attempt\":\"b\",\"content_kind\":\"text\",\"text\":\"background-{index}\"}}"
            )

            pump false

        // The final delta can straddle display rows at narrow widths.
        until
            (fun () ->
                screen.Rows
                |> Array.map _.Trim()
                |> String.concat ""
                |> fun text -> text.Contains "background-35")
            "concurrent replies"

        write "\r"
        let typed = nextWorkRequest ()
        Expect.equal (requireText typed "text") expected "no input lost while output enters scrollback"
        write "\u001b"

        let shortWait () =
            let deadline = DateTime.UtcNow.AddMilliseconds 150.

            while DateTime.UtcNow < deadline do
                pump false

        shortWait ()

        Expect.isFalse
            (requests.ToArray()
             |> Array.exists (fun request -> requireText request "kind" = "control"))
            "Escape dismisses selection or mode without cancelling work"

        write "/files\r"
        let browser = nextWorkRequest ()
        Expect.equal (requireText browser "kind") "workspace" "Files opens while work is active"
        Expect.equal (requireText browser "operation") "list" "Files requests a directory listing"

        emit (
            "{\"kind\":\"workspace\",\"id\":"
            + JsonSerializer.Serialize(requireText browser "id")
            + ",\"items\":{\"path\":\".\",\"items\":[],\"cursor\":null}}"
        )

        until (fun () -> screen.Contains "Path or name" && not ((screen.Rows |> hasComposerBorder))) "full-screen Files"

        write "\u0003"

        until
            (fun () -> (screen.Rows |> hasComposerBorder) && not (screen.Contains "Path or name"))
            "Ctrl+C leaves Files"

        shortWait ()

        Expect.isFalse
            (requests.ToArray()
             |> Array.exists (fun request -> requireText request "kind" = "control"))
            "Ctrl+C dismisses Files without cancelling background work"

        write "\u0003"
        let cancelled = nextWorkRequest ()
        Expect.equal (requireText cancelled "kind") "control" "Ctrl+C sends a control while work is active"
        Expect.equal (requireText cancelled "control") "cancel" "Ctrl+C cancels"
        Expect.equal (requireText cancelled "session") "s" "cancel targets the admitted Session ID"
        write "/new\r"
        shortWait ()
        write "first draft\r"
        let refused = nextWorkRequest ()
        Expect.equal (requireText refused "kind") "message" "new conversation first admission"
        Expect.isFalse (requireText refused "session" = selected) "new conversation has a fresh selector"
        write "second draft\r"

        shortWait ()
        Expect.isTrue requests.IsEmpty "message waits for the creation receipt"

        emit (
            "{\"kind\":\"problem\",\"id\":"
            + JsonSerializer.Serialize(requireText refused "id")
            + ",\"text\":\"creation refused\"}"
        )

        until (fun () -> screen.Contains "creation refused") "creation refusal"
        shortWait ()
        write "\r"
        let retry = nextWorkRequest ()
        Expect.equal (requireText retry "text") "first draft\nsecond draft" "rejected and queued drafts restored"
        Expect.equal (requireText retry "workdir") repository "rejected selector retains its directory"
        write "\u0004"
        let deadline = DateTime.UtcNow.AddSeconds 8.

        while exitStatus.IsNone && DateTime.UtcNow < deadline do
            pump true

        Expect.isSome exitStatus ("Ctrl+D exits the empty composer: " + tail ())
        Expect.equal exitStatus (Some 0) ("client exits cleanly: " + tail ())
        Expect.isTrue (outputText().Contains("\u001b[?1049h")) "client enters the full-screen buffer"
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

let private runKeyboardWorkflow () =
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

    File.SetUnixFileMode(clipboardHelper, UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute)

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

    use listener =
        new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

    let mutable master = -1
    let mutable pid = 0
    let mutable exitStatus: int option = None

    try
        listener.Bind(UnixDomainSocketEndPoint(Path.Combine(agent, "clients.socket")))
        listener.Listen 1
        let childPid, masterFd = startClient repository data environment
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
                    failtestf "timeout: %s: %s" description (tail ())

                pump false

        let untilStable condition duration description =
            let deadline = DateTime.UtcNow.AddSeconds 8.
            let mutable stableSince = None

            while stableSince
                  |> Option.exists (fun since -> DateTime.UtcNow - since >= duration)
                  |> not do
                if DateTime.UtcNow > deadline then
                    failtestf "timeout: %s: %s" description (tail ())

                if condition () then
                    if stableSince.IsNone then
                        stableSince <- Some DateTime.UtcNow
                else
                    stableSince <- None

                pump false

        let settle () =
            let deadline = DateTime.UtcNow.AddMilliseconds 250.

            while DateTime.UtcNow < deadline do
                pump false

        let nextRequest () =
            until (fun () -> not requests.IsEmpty || not readerErrors.IsEmpty) "protocol request"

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

        let send notification = Protocol.encode notification |> emit

        let respond kind id json =
            use document = JsonDocument.Parse(json: string)
            send (Notification.Query(kind, id, document.RootElement))

        let settings =
            """{"version":"v1","effective":{"kind":"stub","model":"fake"},"saved":{"kind":"stub","model":"fake"},"model_choices":["fake","custom-model"],"reasoning_choices":[],"local":{"saved_enabled":true}}"""

        let mutable sessionsResponse = ""

        let text name (request: JsonElement) =
            match request.TryGetProperty(name: string) with
            | true, value when value.ValueKind = JsonValueKind.String ->
                value.GetString() |> Option.ofObj |> Option.defaultValue ""
            | _ -> ""

        let rec expectRequest description matches =
            let request = nextRequest ()

            if matches request then
                request
            else
                match text "kind" request with
                | "settings" when text "operation" request = "get" ->
                    respond "settings" (text "id" request) settings
                    expectRequest description matches
                | "recall" ->
                    respond "recall" (text "id" request) """{"entries":[],"cursor":null}"""
                    expectRequest description matches
                | "sessions" when sessionsResponse <> "" ->
                    respond "sessions" (text "id" request) sessionsResponse
                    expectRequest description matches
                | _ -> failtestf "Expected %s, got %s. PTY: %s" description (request.GetRawText()) (tail ())

        let handshake = nextRequest ()
        Expect.equal (text "kind" handshake) "initialize" "PTY client initializes fake host"
        respond "ready" (text "id" handshake) "{}"
        until (fun () -> screen.Contains "Describe what you want to do.") "initial render"

        let startupSettings =
            expectRequest "startup settings" (fun request -> text "kind" request = "settings")

        respond "settings" (text "id" startupSettings) settings

        // The rest of this test operates only through PTY keyboard input.
        write "/new\r"
        settle ()
        write "/model\r"

        let modelQuery =
            expectRequest "model settings" (fun request -> text "kind" request = "settings")

        respond "settings" (text "id" modelQuery) settings
        until (fun () -> screen.Contains "Current Session. Changes") "model panel"

        for _ in 1..5 do
            write "\t"
            pump false

        write "\r"
        until (fun () -> screen.Contains "Model choices") "model field"
        write "\u001b[Z"
        pump false
        write "\u001b[B"
        pump false
        write "\r"
        until (fun () -> screen.Contains "custom-model") "model choice"
        write "\u001b[Z"
        pump false
        write "\r"
        write "\u001b"
        settle ()

        write "/files\r"

        let files =
            expectRequest "draft workspace list" (fun request ->
                text "kind" request = "workspace" && text "operation" request = "list")

        respond "workspace" (text "id" files) """{"path":".","items":[],"cursor":null}"""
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

        let search =
            expectRequest "reference search" (fun request ->
                text "kind" request = "workspace" && text "operation" request = "search")

        let searchBody =
            JsonSerializer.Serialize
                {| hits =
                    [| {| path = referenceFile
                          preview = "workspace reference" |} |]
                   continuation = "" |}

        respond "workspace" (text "id" search) searchBody

        until
            (fun () -> screen.Contains("> " + referenceFile.Substring(0, min 24 referenceFile.Length)))
            "reference result"

        write "\u001b[B"
        pump false
        write "\r"

        let capture =
            expectRequest "reference capture" (fun request ->
                text "kind" request = "workspace" && text "operation" request = "capture")

        Expect.equal (text "path" capture) referenceFile "keyboard chose the reference"

        let captureBody =
            JsonSerializer.Serialize
                {| token = "capture-pty"
                   path = referenceFile
                   media_type = "text/plain"
                   byte_length = 19
                   preview = "workspace reference" |}

        respond "workspace" (text "id" capture) captureBody
        until (fun () -> screen.Contains "References (1)") "captured reference"
        settle ()

        write "review this note\r"

        let first =
            expectRequest "first message" (fun request -> text "kind" request = "message")

        Expect.equal (text "text" first) "review this note" "message text"
        Expect.equal (text "model" first) "custom-model" "chosen model applies to first message"
        Expect.equal (text "workdir" first) workspace "chosen directory applies to first message"

        let captures =
            first.GetProperty("captures").EnumerateArray()
            |> Seq.map _.GetString()
            |> Seq.toList

        Expect.equal captures [ "capture-pty" ] "retained reference travels by token"
        let selector = text "session" first
        send (Notification.Accepted(text "id" first, "workflow-session", "first-input", 1L))

        let snapshot =
            { session = "workflow-session"
              selector = selector
              title = None
              preview = ""
              parent = None
              state = "idle"
              goal = None
              binding =
                { model = "custom-model"
                  reasoning_effort = None
                  workdir = workspace
                  tools = []
                  read_scope = []
                  write_scope = [] }
              balance = None
              tokens_charged = 0L
              blocked_calls = []
              running_calls = 0
              context =
                { estimated_tokens = None
                  window_tokens = 10000L } }

        send (Notification.Session snapshot)
        send (Notification.Reply("workflow-session", "reply-call", 2L, "reply selection marker", None, None))
        until (fun () -> screen.Contains "reply selection marker") "visible reply"

        write "/search\r"
        settle ()
        write "selection\r"

        let history =
            expectRequest "conversation search" (fun request ->
                text "kind" request = "recall" && text "query" request = "selection")

        Expect.equal (text "session_id" history) "workflow-session" "search targets current conversation"

        respond
            "recall"
            (text "id" history)
            """{"entries":[{"id":"call:reply-call","label":"Agent","text":"reply selection marker"}],"cursor":null}"""

        until (fun () -> screen.Contains "Agent · reply selection marker") "visible search hit"
        Expect.isTrue (screen.Contains "Find in conversation") "search picker is visible before dismissal"
        write "\u001b"

        untilStable
            (fun () -> not (screen.Contains "Find in conversation"))
            (TimeSpan.FromMilliseconds 250.)
            "search dismissed"

        write "/copy\r"

        let copyRead =
            expectRequest "copy retained reply" (fun request ->
                text "kind" request = "recall" && text "view" request = "record_text")

        Expect.equal (text "session_id" copyRead) "workflow-session" "copy reads current reply"
        Expect.equal (text "field" copyRead) "text" "copy requests exact reply bytes"

        respond
            "recall"
            (text "id" copyRead)
            """{"entry":"call:reply-call","field":"text","range_start":0,"range_end":22,"total_bytes":22,"complete":true,"text":"reply selection marker"}"""

        until (fun () -> File.Exists clipboard) "fake clipboard captured reply"
        Expect.equal (File.ReadAllText clipboard) "reply selection marker" "fake clipboard receives exact reply"

        write "/changes\r"

        let changes =
            expectRequest "Git changes" (fun request ->
                text "kind" request = "workspace" && text "operation" request = "git_status")

        let changesBody =
            JsonSerializer.Serialize
                {| repository = workspace
                   entries =
                    [| {| path = referenceFile
                          index = ""
                          worktree = "M" |} |]
                   cursor = "" |}

        respond "workspace" (text "id" changes) changesBody

        until (fun () -> screen.Contains "M /tm") "changed file"
        Expect.isTrue (screen.Contains "Diff:") "Changes exposes its comparison control"
        Expect.isTrue (screen.Contains "Refresh") "Changes keeps its direct refresh action"
        Expect.isFalse (screen.Contains "Path or name") "Changes has no file search field"
        Expect.isFalse (screen.Contains "Show ignored") "Changes omits file-only options"

        for _ in 1..4 do
            write "\t"
            settle ()

        write "\r"

        let diff =
            expectRequest "Git diff" (fun request ->
                text "kind" request = "workspace" && text "operation" request = "git_diff")

        Expect.equal (text "path" diff) referenceFile "diff targets selected file"

        let diffText = "diff --git a/note.txt b/note.txt\n+workflow diff marker\n"
        let diffLength = Encoding.UTF8.GetByteCount diffText

        let diffBody =
            JsonSerializer.Serialize
                {| path = referenceFile
                   comparison = "index to working tree"
                   diff = diffText
                   range_start = 0
                   range_end = diffLength
                   total_bytes = diffLength
                   source_version = "git-version-pty"
                   complete = true |}

        respond "workspace" (text "id" diff) diffBody
        until (fun () -> screen.Contains "workflow diff marker") "visible Git diff"
        write "\u001b"
        settle ()
        write "\u001b"
        settle ()
        write "\t"
        settle ()

        write "@note\r"

        let secondSearch =
            expectRequest "second reference search" (fun request ->
                text "kind" request = "workspace" && text "operation" request = "search")

        respond "workspace" (text "id" secondSearch) searchBody
        settle ()
        write "\u001b[B"
        pump false
        write "\r"

        let secondCapture =
            expectRequest "second reference capture" (fun request ->
                text "kind" request = "workspace" && text "operation" request = "capture")

        respond "workspace" (text "id" secondCapture) captureBody
        settle ()
        write "\u001b[Z"
        pump false
        write "\r"
        until (fun () -> screen.Contains "1 retained reference") "references panel"

        for _ in 1..2 do
            write "\t"
            settle ()

        write "\r"
        until (fun () -> screen.Contains "workspace reference") "captured reference reader"

        for _ in 1..2 do
            write "\t"
            settle ()

        write "\r"
        until (fun () -> screen.Contains "Remove reference") "reference actions"

        for _ in 1..5 do
            write "\t"
            settle ()

        write "\r"
        until (fun () -> not (screen.Contains "References (1)")) "reference removed"
        write "\u001b"
        settle ()
        write "\t"
        settle ()

        let child =
            { snapshot with
                session = "child-id"
                selector = "child"
                title = Some "Child analysis"
                parent = Some "workflow-session" }

        send (Notification.Session child)
        write "/sessions\r"

        let sessionList =
            expectRequest "session list" (fun request -> text "kind" request = "sessions")

        let sessionsBody =
            JsonSerializer.Serialize
                {| entries =
                    [| {| session = "workflow-session"
                          selector = selector
                          title = "Root analysis"
                          preview = ""
                          parent = ""
                          state = "idle"
                          activity = "Idle"
                          priority = 2
                          last_activity = 2
                          binding = {| workdir = workspace |} |}
                       {| session = "child-id"
                          selector = "child"
                          title = "Child analysis"
                          preview = ""
                          parent = "workflow-session"
                          state = "idle"
                          activity = "Idle"
                          priority = 2
                          last_activity = 3
                          binding = {| workdir = workspace |} |} |]
                   cursor = "" |}

        sessionsResponse <- sessionsBody
        respond "sessions" (text "id" sessionList) sessionsBody
        until (fun () -> screen.Contains "↳") "visible child conversation"

        for _ in 1..7 do
            write "\t"
            settle ()

        write "\u001b[B"
        pump false
        write "\r"

        let childHistory =
            expectRequest "child history" (fun request ->
                text "kind" request = "recall" && text "session_id" request = "child-id")

        respond "recall" (text "id" childHistory) """{"entries":[],"cursor":null}"""
        settle ()

        let call =
            { session = "child-id"
              call = "tool-call"
              target = "demo.inspect"
              state = "running"
              sequence = 4L
              attempt = Some "tool-attempt"
              arguments = Some "inspection argument marker"
              result = None
              problem = None
              retry_at = None }

        send (Notification.Call call)
        until (fun () -> screen.Contains "demo.inspect") "visible child tool"
        write "\u001b[Z"
        settle ()
        write "\r"

        let toolDetail =
            expectRequest "tool detail" (fun request ->
                text "kind" request = "recall" && text "record" request = "tool-call")

        respond
            "recall"
            (text "id" toolDetail)
            """{"entries":[{"id":"call:tool-call","kind":"tool","label":"demo.inspect","text":"inspection argument marker","state":"running","call":"tool-call","sequence":4,"record":"call:tool-call","arguments":"inspection argument marker"}],"cursor":null}"""

        until (fun () -> screen.Contains "inspection argument marker") "visible tool detail"
        write "\u001b"
        settle ()
        write "\t"
        settle ()

        write "/settings\r"

        let settingsQuery =
            expectRequest "session settings" (fun request -> text "kind" request = "settings")

        respond "settings" (text "id" settingsQuery) settings
        settle ()

        for _ in 1..4 do
            write "\t"
            settle ()

        write "\r"
        until (fun () -> screen.Contains "Automatic copy:") "interface preferences"

        for _ in 1..11 do
            write "\t"
            settle ()

        write "\r"

        let preferencesPath = Path.Combine(agent, "tui.json")
        until (fun () -> File.Exists preferencesPath) "saved status order"
        use preferences = JsonDocument.Parse(File.ReadAllText preferencesPath)

        let statusOrder =
            preferences.RootElement.GetProperty("status_fields").EnumerateArray()
            |> Seq.map _.GetString()
            |> Seq.toList

        Expect.equal statusOrder [ "tokens"; "model" ] "keyboard moved tokens before model"
        write "\u001b"
        settle ()
        write "\u001b"
        settle ()
        write "\u001b"
        settle ()
        write "\t"
        settle ()

        write "/run in terminal\r"
        settle ()
        let handoffFile = Path.Combine(data, "handoff.txt")
        write ("printf PTY_HANDOFF > " + handoffFile)
        settle ()
        write "\t"
        settle ()
        write "\r"

        until (fun () -> File.Exists handoffFile) "interactive terminal command"
        Expect.equal (File.ReadAllText handoffFile) "PTY_HANDOFF" "external shell ran with terminal handoff"

        write "\u001b"
        settle ()

        write "\u0004"

        let deadline = DateTime.UtcNow.AddSeconds 8.

        while exitStatus.IsNone && DateTime.UtcNow < deadline do
            pump true

        Expect.equal exitStatus (Some 0) ("PTY workflow exits cleanly: " + tail ())
        reading.Wait(TimeSpan.FromMilliseconds 100.) |> ignore
    finally
        if pid > 0 && exitStatus.IsNone then
            Linux.kill (pid, 9) |> ignore
            let mutable status = 0
            Linux.waitpid (pid, &status, 0) |> ignore

        if master >= 0 then
            Linux.close master |> ignore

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

                    run ()
                testCase "one keyboard workflow runs in a real PTY"
                <| fun _ ->
                    if not (OperatingSystem.IsLinux()) then
                        skiptest "Linux PTY required"

                    runKeyboardWorkflow () ] ]
