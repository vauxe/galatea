module Galatea.App.ToolAdapterTests

open Galatea.Core
open Galatea.App.Common
open System
open System.Diagnostics
open System.IO
open System.Net
open System.Net.Http
open System.Net.Sockets
open System.Runtime.InteropServices
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open FsCheck
open FsCheck.FSharp
open Galatea.App.ImageFixture
open Galatea.App.Backend
open Galatea.App.Fixtures
open Galatea.App.Providers
open Galatea.App.Tools
open Galatea.Agent
open Galatea.Tests

module private SandboxProbe =
    [<DllImport("libc", EntryPoint = "open", SetLastError = true)>]
    extern int openFile(string path, int flags, uint32 mode)

    [<DllImport("libc", SetLastError = true)>]
    extern int socket(int domain, int kind, int protocol)

    [<DllImport("libc", SetLastError = true)>]
    extern int socketpair(int domain, int kind, int protocol, [<Out>] int[] descriptors)

    [<DllImport("libc", SetLastError = true)>]
    extern nativeint send(int fd, byte[] buffer, unativeint count, int flags)

    [<DllImport("libc", SetLastError = true)>]
    extern nativeint recv(int fd, [<Out>] byte[] buffer, unativeint count, int flags)

    [<DllImport("libc", EntryPoint = "syscall", SetLastError = true)>]
    extern nativeint ioUringSetup(nativeint number, uint32 entries, byte[] parameters)

    let private close fd =
        Galatea.Terminal.Libc.close fd |> ignore

    let private expectDenied operation allowed acquire =
        let fd = acquire ()
        let error = Marshal.GetLastPInvokeError()

        if fd >= 0 then
            close fd

        Expect.equal fd -1 operation
        Expect.contains allowed error operation

    let run config hostSocket =
        Expect.isFalse (Path.Exists config) "config is hidden"
        Expect.isFalse (Path.Exists hostSocket) "host socket is hidden"
        // Match open(path, "r") and open(path, "w"), including creation and truncation.
        for flags in [ 0; 0o1 ||| 0o100 ||| 0o1000 ] do
            expectDenied "open protected config" [ 2; 30; 13 ] (fun () -> openFile (config, flags, 0o666u))

        use externalSocket =
            new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)

        use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 1.)

        try
            externalSocket
                .ConnectAsync(IPEndPoint(IPAddress.Parse "198.51.100.1", 80), timeout.Token)
                .GetAwaiter()
                .GetResult()

            failtest "external TCP connection succeeded"
        with :? SocketException as error ->
            Expect.equal error.SocketErrorCode SocketError.NetworkUnreachable "external TCP has no route"

        expectDenied "AF_UNIX socket" [ 1 ] (fun () -> socket (1, 1, 0))
        let pair = Array.zeroCreate<int> 2
        Expect.equal (socketpair (1, 1, 0, pair)) 0 "AF_UNIX socketpair is allowed"
        let payload = [| byte 'x' |]
        let received = Array.zeroCreate<byte> 1

        try
            Expect.equal
                (UnixPty.retryInterrupted (fun () -> send (pair[0], payload, 1un, 0)))
                1n
                "send over socketpair"

            Expect.equal
                (UnixPty.retryInterrupted (fun () -> recv (pair[1], received, 1un, 0)))
                1n
                "receive over socketpair"

            Expect.equal received payload "socketpair payload"
        finally
            close pair[0]
            close pair[1]

        use listener =
            new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)

        use client =
            new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)

        listener.Bind(IPEndPoint(IPAddress.Loopback, 0))
        listener.Listen 1
        use localTimeout = new CancellationTokenSource(TimeSpan.FromSeconds 1.)
        client.ConnectAsync(nonNull listener.LocalEndPoint, localTimeout.Token).GetAwaiter().GetResult()
        use connection = listener.AcceptAsync(localTimeout.Token).GetAwaiter().GetResult()
        client.SendTimeout <- 1000
        connection.ReceiveTimeout <- 1000
        Expect.equal (client.Send payload) 1 "send over loopback"
        received[0] <- 0uy
        Expect.equal (connection.Receive received) 1 "receive over loopback"
        Expect.equal received payload "loopback payload"

        let result = ioUringSetup (425n, 1u, Array.zeroCreate 128)
        let error = Marshal.GetLastPInvokeError()

        if result >= 0n then
            close (int result)

        Expect.equal result -1n "io_uring_setup is denied"
        Expect.equal error 1 "io_uring_setup returns EPERM"

let tryRunSandboxProbe (argv: string array) =
    match argv with
    | [| "--sandbox-probe"; config; hostSocket |] ->
        try
            SandboxProbe.run config hostSocket
            Some 0
        with error ->
            eprintfn "%O" error
            Some 1
    | _ -> None

[<NoEquality; NoComparison>]
type private Harness =
    {
        context: ToolContext
        directory: string
        sessionDirectory: string
        output: unit -> string
    }

let private capabilities child access =
    {
        workspace = Workspace.Dir("/fixture", access)
        isChild = child
        mode = PermissionMode.Default
        allowUnsandboxed = true
    }

let private selected (tools: ToolSet) child access =
    ToolCatalog.SelectAdapters(tools.snapshot (), capabilities child access)
    |> Map.values
    |> List.ofSeq

let private harness (root: string) =
    let directory = Path.Combine(root, "work")
    let sessionDirectory = Path.Combine(root, "session")
    Directory.CreateDirectory directory |> ignore
    Directory.CreateDirectory sessionDirectory |> ignore
    let buffer = StringBuilder()

    let context: ToolContext =
        {
            isChild = false
            session = SessionId "session"
            turn = MessageId "turn"
            settings =
                {
                    providerProfile = None
                    instructions = None
                    model = ""
                    effort = None
                    workspace = Galatea.Agent.Workspace.Dir(Path.GetTempPath(), WorkspaceAccess.ReadWrite)
                    extraDirs = []
                    profile = None
                    rawPrompt = false
                    tools = Set.empty
                    mode = PermissionMode.Default
                    escalation = EscalationPolicy.Auto
                }
            directory = Some directory
            sessionDirectory = sessionDirectory
            worktreeReads = fun _ -> Task.FromResult(Ok(None, []))
            reviewedPath = None
            reviewedRevision = None
            offeredTools = fun () -> []
            commitObservation = fun commit -> commit ()
            yieldTurn = ignore
            write = fun text -> lock buffer (fun () -> buffer.Append text |> ignore)
            save =
                fun name bytes ->
                    let relative = Path.Combine("files", name)
                    let path = Path.Combine(sessionDirectory, relative)
                    Directory.CreateDirectory(Path.GetDirectoryName path |> nonNull) |> ignore
                    File.WriteAllBytes(path, bytes)
                    FileRef relative
        }

    {
        context = context
        directory = directory
        sessionDirectory = sessionDirectory
        output = fun () -> lock buffer (fun () -> buffer.ToString())
    }

let private scope (h: Harness) : ToolScope =
    {
        directory = Some h.directory
        workspace = h.context.settings.workspace
        sessionDirectory = h.sessionDirectory
    }

let private args (value: obj) = TestJson.text value

let private outcomeOf (operation: Task<ToolResult>) =
    task {
        let! result = operation
        return result.outcome
    }

let private run (adapter: ToolAdapter) (h: Harness) (value: obj) =
    adapter.run h.context (args value) CancellationToken.None |> outcomeOf

let private returnedText outcome =
    match outcome with
    | Outcome.Returned parts ->
        parts
        |> List.choose (function
            | Part.Text text -> Some text
            | _ -> None)
        |> String.concat "\n"
    | other -> failtestf "Expected a returned outcome; received %O" other

let private failedText outcome =
    match outcome with
    | Outcome.Failed text -> text
    | other -> failtestf "Expected a failed outcome; received %O" other

let private fileCase name (action: Harness -> Task<unit>) =
    testCaseTask name (fun () -> withDirectory "galatea-tools-" (fun root -> action (harness root)))

let private png () = solidPng 8 4 Colors.coral

let private quote (text: string) =
    "'" + text.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'"

[<DllImport("libc")>]
extern uint32 private umask(uint32 mask)

let private atomicWriteTests =
    [
        testSequenced (
            fileCase "private files stay owner only with a permissive umask" (fun h ->
                task {
                    let original = umask 0o022u

                    try
                        let privatePath = Path.Combine(h.directory, "private")
                        umask 0u |> ignore
                        SafeFs.writePrivate privatePath [| 1uy |]
                        Expect.equal (int (File.GetUnixFileMode privatePath)) 0o600 "private content"
                    finally
                        umask original |> ignore
                })
        )

        testSequenced (
            fileCase "libc creation and status flags preserve file boundary semantics" (fun h ->
                task {
                    let path = Path.Combine(h.directory, "native")
                    let link = Path.Combine(h.directory, "link")
                    let flags = Galatea.UnixFileStatus.openFlags ()

                    let create =
                        flags.writeOnly ||| flags.closeOnExec ||| flags.create ||| flags.noFollow

                    let mode = 0o600
                    let original = umask 0u

                    try
                        let fd = Galatea.UnixFileStatus.openCreate path (create ||| flags.exclusive) mode
                        Expect.isGreaterThanOrEqual fd 0 "open accepts variadic mode"
                        use _handle = new Microsoft.Win32.SafeHandles.SafeFileHandle(nativeint fd, true)
                        Expect.equal (int (File.GetUnixFileMode path)) mode "open creates owner-only files"

                        let initial = Galatea.UnixFileStatus.statusFlags fd
                        Expect.isGreaterThanOrEqual initial 0 "F_GETFL succeeds"
                        Expect.equal (initial &&& flags.nonBlock) 0 "initially blocking"
                        Expect.equal (Galatea.UnixFileStatus.setNonBlocking fd true) 0 "F_SETFL enables nonblocking"

                        Expect.equal
                            (Galatea.UnixFileStatus.statusFlags fd)
                            (initial ||| flags.nonBlock)
                            "only O_NONBLOCK is added"

                        Expect.equal (Galatea.UnixFileStatus.setNonBlocking fd false) 0 "F_SETFL clears nonblocking"

                        Expect.equal
                            (Galatea.UnixFileStatus.statusFlags fd)
                            initial
                            "other flags survive the round trip"

                        File.CreateSymbolicLink(link, path) |> ignore

                        let rejected result errno =
                            let observed = Marshal.GetLastPInvokeError()

                            if result >= 0 then
                                use unexpected =
                                    new Microsoft.Win32.SafeHandles.SafeFileHandle(nativeint result, true)

                                failtest "The libc open unexpectedly succeeded."

                            Expect.equal observed errno "native refusal"

                        Galatea.UnixFileStatus.openCreate path (create ||| flags.exclusive) mode
                        |> fun fd -> rejected fd 17

                        let loop = if OperatingSystem.IsMacOS() then 62 else 40
                        Galatea.UnixFileStatus.openCreate link create mode |> fun fd -> rejected fd loop

                        Galatea.UnixFileStatus.withSyncDirectory h.directory (fun parent ->
                            let openAt name flags =
                                Galatea.UnixFileStatus.openAtCreate parent name flags mode

                            let fd = openAt "child" (create ||| flags.exclusive ||| flags.nonBlock)
                            Expect.isGreaterThanOrEqual fd 0 "openat accepts variadic mode"
                            use child = new Microsoft.Win32.SafeHandles.SafeFileHandle(nativeint fd, true)

                            Expect.equal
                                (int (File.GetUnixFileMode(Path.Combine(h.directory, "child"))))
                                mode
                                "openat mode"

                            Expect.equal
                                (Galatea.UnixFileStatus.statusFlags fd &&& flags.nonBlock)
                                flags.nonBlock
                                "openat uses O_NONBLOCK"

                            openAt "child" (create ||| flags.exclusive) |> fun fd -> rejected fd 17
                            openAt "link" create |> fun fd -> rejected fd loop)
                    finally
                        umask original |> ignore
                })
        )

        fileCase "buffered writes retain both set-ID bits after the last kernel write"
        <| fun h ->
            task {
                let path = Path.Combine(h.directory, "executable")
                File.WriteAllText(path, "original")
                File.SetUnixFileMode(path, enum 0o6755)
                let applied = int (File.GetUnixFileMode path)

                if OperatingSystem.IsLinux() then
                    Expect.equal applied 0o6755 "fixture applied both set-ID bits"
                else
                    Expect.equal (applied &&& 0o4000) 0o4000 "fixture applied set-UID"

                SafeFs.replaceFile path "short"B (enum applied) (fun publish -> publish ())
                Expect.equal (File.ReadAllText path) "short" "small buffered replacement"
                Expect.equal (int (File.GetUnixFileMode path)) applied "full applied mode survived flush"
            }

        fileCase "a replaced temporary inode is refused and cleanup preserves the external entry"
        <| fun h ->
            task {
                let swap publish =
                    let temporary = Directory.GetFiles(h.directory, "*.galatea.tmp") |> Array.exactlyOne
                    File.Delete temporary
                    File.WriteAllText(temporary, "substitute")
                    publish ()

                let target = Path.Combine(h.directory, "target")

                Expect.throwsT<IOException>
                    (fun () -> SafeFs.replaceFile target "original"B (enum 0o600) swap)
                    "refuse changed temporary file"

                Expect.isFalse (File.Exists target) "target was never published"
                let replacement = Directory.GetFiles h.directory |> Array.exactlyOne
                Expect.equal (File.ReadAllText replacement) "substitute" "external inode survives cleanup"
            }

        fileCase "write refuses a destination symlink installed at the commit gate"
        <| fun h ->
            task {
                let victim = Path.Combine(h.sessionDirectory, "outside")
                File.WriteAllText(victim, "original")
                let path = Path.Combine(h.directory, "leaf")

                let onCommit commit =
                    File.CreateSymbolicLink(path, victim) |> ignore
                    commit ()

                Expect.throwsT<IOException>
                    (fun () -> SafeFs.replaceFile path "updated"B (enum 0o600) onCommit)
                    "late symlink refused"

                Expect.equal (File.ReadAllText victim) "original" "target preserved"
                Expect.isEmpty (Directory.GetFiles(h.directory, "*.galatea.tmp")) "temporary removed"
            }

        fileCase "record windows honor offsets on regular bounded input"
        <| fun h ->
            task {
                let path = Path.Combine(h.directory, "window")
                File.WriteAllText(path, "abcdefghij")

                for offset, expected in [ 0L, "abc"; 5L, "fgh" ] do
                    Expect.equal
                        (BackendFiles.readWindow offset 3 path)
                        (Ok(10L, Encoding.ASCII.GetBytes expected))
                        "bytes at offset"
            }

    ]

let private readTests =
    [
        fileCase "read numbers lines and honors offset and limit"
        <| fun h ->
            task {
                File.WriteAllText(Path.Combine(h.directory, "a.txt"), "one\ntwo\nthree\nfour\n")

                let! all =
                    run Composition.readFile h (TestJson.objectValue [ "path", box ("a.txt") ])

                Expect.equal (returnedText all) "     1\tone\n     2\ttwo\n     3\tthree\n     4\tfour\n" "all lines"

                let! window =
                    run
                        Composition.readFile
                        h
                        (TestJson.objectValue [ "path", box ("a.txt"); "offset", box (2); "limit", box (2) ])

                Expect.equal
                    (returnedText window)
                    "     2\ttwo\n     3\tthree\n(More lines follow. Continue with offset 4.)\n"
                    "a window names the next offset"

                let! past =
                    run Composition.readFile h (TestJson.objectValue [ "path", box ("a.txt"); "offset", box (9) ])

                Expect.stringContains (failedText past) "past the end" "an offset past the end is refused"
            }

        fileCase "a large explicit read window stops at its encoded page budget"
        <| fun h ->
            task {
                let path = Path.Combine(h.directory, "large.txt")
                File.WriteAllText(path, String('\n', 2_000_000))

                let read offset =
                    run
                        Composition.readFile
                        h
                        (TestJson.objectValue
                            [ "path", box "large.txt"; "offset", box offset; "limit", box Int32.MaxValue ])

                let! first = read 1
                let page = returnedText first
                let lines = page.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                Expect.isLessThanOrEqual (Encoding.UTF8.GetByteCount page) FileText.maximumPageBytes "page fits"
                let next = lines.Length

                Expect.equal
                    lines[lines.Length - 1]
                    $"(More lines follow. Continue with offset %d{next}.)"
                    "exact next offset"

                let! second = read next
                Expect.stringStarts (returnedText second) $"%6d{next}\t\n" "no skipped row"
            }

        fileCase "text read preserves UTF-8 across the sample boundary"
        <| fun h ->
            task {
                let path = Path.Combine(h.directory, "sample.txt")
                let bytes = Encoding.UTF8.GetBytes(String('a', 8190) + "\n界end")
                File.WriteAllBytes(path, bytes)

                let! window =
                    run Composition.readFile h (TestJson.objectValue [ "path", box ("sample.txt"); "offset", box (2) ])

                Expect.equal (returnedText window) "     2\t界end\n" "the sampled byte and remaining UTF-8 bytes join"

            }

        fileCase "read resolves Session files under the Session directory"
        <| fun h ->
            task {
                Directory.CreateDirectory(Path.Combine(h.sessionDirectory, "tasks")) |> ignore
                File.WriteAllText(Path.Combine(h.sessionDirectory, "tasks", "t1.out"), "task output\n")

                let! outcome =
                    run Composition.readFile h (TestJson.objectValue [ "path", box ("tasks/t1.out") ])

                Expect.equal (returnedText outcome) "     1\ttask output\n" "the task output file is read"

                let! missing =
                    run Composition.readFile h (TestJson.objectValue [ "path", box ("tasks/none.out") ])

                Expect.stringContains
                    (failedText missing)
                    (Path.Combine(h.directory, "tasks"))
                    "absent Session files resolve in the working directory"
            }

        fileCase "read saves images on an unconfigured host and requests can include them"
        <| fun h ->
            task {
                let bytes = png ()
                File.WriteAllBytes(Path.Combine(h.directory, "pixel.png"), bytes)

                let config = Config.parse """{}""" |> Result.defaultWith failtest

                let! started =
                    Composition.services h.directory (ClientSettings.State(h.directory, config)) CancellationToken.None

                let services = started |> Result.defaultWith failtest

                let settings: Settings =
                    {
                        providerProfile = None
                        instructions = None
                        model = ""
                        effort = None
                        workspace = Galatea.Agent.Workspace.Dir(h.directory, WorkspaceAccess.ReadWrite)
                        extraDirs = []
                        profile = None
                        rawPrompt = false
                        tools = Set.empty
                        mode = PermissionMode.Default
                        escalation = EscalationPolicy.Ask
                    }

                let! unconfigured =
                    (services.model ModelThinking.Configured settings).stream
                        {
                            settings = settings
                            instructions = ""
                            tools = []
                            messages = []
                            responseSchema = None
                        }
                        (fun _ _ -> failtest "unconfigured provider emitted a delta")
                        CancellationToken.None

                match unconfigured with
                | Error error ->
                    Expect.equal error.kind ProviderErrorKind.Authentication "setup error"
                    Expect.isFalse error.started "no upstream request"
                    Expect.stringContains error.message "/config" "setup guidance"
                | Ok _ -> failtest "unconfigured host returned a model reply"

                let read =
                    (services.tools.snapshot ()).adapters
                    |> List.find (fun tool -> tool.spec.name = "read")

                let! outcome = run read h (TestJson.objectValue [ "path", box ("pixel.png") ])
                do! services.close ()

                match outcome with
                | Outcome.Returned [ Part.Text text; Part.Image(FileRef file, mediaType) ] ->
                    Expect.stringContains text "8x4" "the description has the dimensions"
                    Expect.equal mediaType "image/png" "the media type is kept"
                    let saved = File.ReadAllBytes(Path.Combine(h.sessionDirectory, file))
                    Expect.equal saved bytes "the prepared image is saved in the Session"
                | other -> failtestf "unexpected image outcome: %O" other
            }

        fileCase "read rejects invalid UTF-8 beyond the requested window"
        <| fun h ->
            task {
                let path = Path.Combine(h.directory, "text.txt")
                let bytes = Array.concat [ "first\n"B; Array.create 8192 (byte 'x'); [| 0xffuy |] ]
                File.WriteAllBytes(path, bytes)

                let! reading =
                    run Composition.readFile h (TestJson.objectValue [ "path", box (path); "limit", box (1) ])

                Expect.stringContains (failedText reading) "not UTF-8 text" "read validates the entire input"

            }

        fileCase "read refuses directories, missing files, and binary files"
        <| fun h ->
            task {
                File.WriteAllBytes(Path.Combine(h.directory, "blob.bin"), [| 1uy; 0uy; 2uy |])

                let! directory =
                    run Composition.readFile h (TestJson.objectValue [ "path", box (".") ])

                let! missing =
                    run Composition.readFile h (TestJson.objectValue [ "path", box ("none.txt") ])

                let! binary =
                    run Composition.readFile h (TestJson.objectValue [ "path", box ("blob.bin") ])

                Expect.stringContains (failedText directory) "directory" "directories are refused"
                Expect.stringContains (failedText missing) "not found" "missing files are refused"
                Expect.stringContains (failedText binary) "binary" "binary files are refused"
            }
    ]

module private Fifo =
    [<DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)>]
    extern int create(string path, uint32 mode)

let private fifoTests =
    [
        fileCase "read promptly refuses a FIFO without a writer"
        <| fun h ->
            task {
                if not (OperatingSystem.IsLinux()) then
                    skiptest "This FIFO fixture uses Linux."

                let path = Path.Combine(h.directory, "pipe")
                Expect.equal (Fifo.create (path, 0o600u)) 0 "FIFO created"

                let! reading =
                    Task
                        .Run<Outcome>(fun () ->
                            run Composition.readFile h (TestJson.objectValue [ "path", box (path) ]))
                        .WaitAsync(TimeSpan.FromSeconds 2.)

                Expect.stringContains (failedText reading) "seekable" "read refuses nonseekable input"

            }
    ]

let private targetTests =
    [
        fileCase "targets resolve what each call acts on"
        <| fun h ->
            task {
                let s = scope h
                Directory.CreateDirectory(Path.Combine(h.sessionDirectory, "results")) |> ignore
                File.WriteAllText(Path.Combine(h.sessionDirectory, "results", "r.txt"), "saved")

                Expect.equal
                    (Composition.readFile.target s (args (TestJson.objectValue [ "path", box ("src/a.fs") ])))
                    (Ok(Target.Path(Path.Combine(h.directory, "src", "a.fs"))))
                    "relative reads resolve in the working directory"

                Expect.equal
                    (Composition.readFile.target s (args (TestJson.objectValue [ "path", box ("results/r.txt") ])))
                    (Ok(Target.Path(Path.Combine(h.sessionDirectory, "results", "r.txt"))))
                    "Session files resolve in the Session directory"

                Expect.equal
                    (ShellTool.target
                        true
                        (ShellAccess.Workspace NetworkAccess.Offline)
                        (args (TestJson.objectValue [ "command", box ("git status && ls") ])))
                    (Ok(Target.Scope CommandScope.OfflineSandbox))
                    "shell targets the command"

                Expect.isError
                    (Composition.readFile.target s """{"path":"a","extra":1}""")
                    "unknown arguments are refused"

                Expect.isError
                    (ShellTool.target
                        true
                        (ShellAccess.Workspace NetworkAccess.Offline)
                        (args (TestJson.objectValue [ "command", box ("ls"); "timeout_ms", box (0) ])))
                    "timeouts are positive"

                Expect.isError (Composition.readFile.target s "[]") "arguments must be an object"
            }
    ]

let private sandboxFixture access workdir data : SandboxPolicy =
    {
        workdir = workdir
        tempRoot = "/fixture-temp-root"
        tempDirectory =
            match access with
            | ShellAccess.Workspace _
            | ShellAccess.ChildWorkspace -> Some "/fixture-temp-root/session"
            | ShellAccess.ReadOnly
            | ShellAccess.ReviewWorktree -> None
        credentials =
            {
                deniedPaths = [ data ]
                masks = [ CredentialMask.Directory data ]
            }
        readablePaths = []
        worktreeRoot = None
        allowedReadWorktrees = []
        extraReadOnlyDirs = []
        extraReadWriteDirs = []
        readOnlyPaths = []
        readOnlyAliases = []
        access = access
    }

let private linkNullCredentials (h: Harness) =
    for name in [ ".npmrc"; ".netrc" ] do
        File.CreateSymbolicLink(Path.Combine(h.directory, name), "/dev/null") |> ignore

let private sandboxTests =
    [
        fileCase "symlink resolution spends one budget across parents and targets"
        <| fun h ->
            task {
                let path index =
                    Path.Combine(h.directory, $"s%d{index}")

                Directory.CreateSymbolicLink(path 0, ".") |> ignore

                for index in 1..12 do
                    let prior = $"s%d{index - 1}"
                    Directory.CreateSymbolicLink(path index, prior + "/" + prior) |> ignore

                let root = HostFilePath.resolveRealPath h.directory
                Expect.equal (HostFilePath.resolveRealPath (path 4)) root "31 expansions still fit"
                Expect.isError (HostFilePath.resolveRealPath (path 5)) "63 expansions exceed 40"
                let timer = Stopwatch.StartNew()
                Expect.isError (HostFilePath.resolveRealPath (path 12)) "must stop at 40 expansions"
                Expect.isLessThan timer.Elapsed (TimeSpan.FromSeconds 3.) "bounded lookup"
            }

        fileCase "the Session temp emptiness check stops after the first real entry"
        <| fun h ->
            task {
                for name in [ "first"; "second" ] do
                    File.WriteAllText(Path.Combine(h.directory, name), "")

                Galatea.UnixFileStatus.withSyncDirectory h.directory (fun fd ->
                    let seen = ResizeArray<string>()

                    let found =
                        Galatea.UnixFileStatus.existsName fd h.directory (fun name ->
                            seen.Add name
                            true)

                    Expect.isTrue found "nonempty"
                    Expect.hasLength seen 1 "short circuit"
                    Expect.contains [ "first"; "second" ] seen[0] "dot entries were skipped")
            }

        fileCase "Session temp rejects unsafe names, links and shared directories"
        <| fun h ->
            task {
                let root = SessionTemp.root h.sessionDirectory |> ok
                Expect.equal root (h.sessionDirectory + "-tmp") "private sibling of data"

                Expect.equal
                    (WorktreeHost.root h.sessionDirectory |> ok)
                    (h.sessionDirectory + "-worktrees")
                    "worktree sibling"

                let prepare name =
                    SessionTemp.prepare root (SessionId name)

                for id in [ ""; "."; ".."; "nested/path"; "../escape"; h.directory ] do
                    Expect.isError (prepare id) "Session ID must be one safe segment"

                Expect.isFalse (Directory.Exists root) "validation does not create temp"

                Directory.CreateSymbolicLink(root, h.directory) |> ignore
                Expect.isError (SessionTemp.root h.sessionDirectory) "refuse symlinked root"
                Expect.isError (prepare "session") "reject a root replaced after resolution"
                Directory.Delete root

                let privateMode =
                    UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute

                Directory.CreateDirectory(root, privateMode) |> ignore
                let prior = Path.Combine(root, "unrelated")
                File.WriteAllText(prior, "keep")
                Expect.isError (prepare "session") "do not adopt an unrelated sibling"
                Expect.equal (File.ReadAllText prior) "keep" "preserve existing content"
                File.Delete prior
                let path = prepare "session" |> ok

                for dir in [ root; path ] do
                    Expect.equal (File.GetUnixFileMode dir) privateMode "owner-only directories"
                    File.SetUnixFileMode(dir, privateMode ||| UnixFileMode.GroupRead)
                    Expect.isError (prepare "session") "refuse shared directory"
                    File.SetUnixFileMode(dir, privateMode)

                Directory.CreateSymbolicLink(Path.Combine(root, "peer"), h.directory) |> ignore
                Expect.isError (prepare "peer") "refuse a link in place of the Session"
                let cache = Path.Combine(path, ".galatea-cache", "pip")
                Directory.Delete cache
                Directory.CreateSymbolicLink(cache, h.directory) |> ignore
                Expect.isError (prepare "session") "refuse a redirected cache"
                Expect.isEmpty (Directory.GetFileSystemEntries h.directory) "links never receive scratch contents"
            }

        fileCase "credential links to /dev/null require read approval without masking the device"
        <| fun h ->
            task {
                linkNullCredentials h
                let credentials = PathPolicy.credentials h.directory h.sessionDirectory |> ok
                let root = SessionTemp.root h.sessionDirectory |> ok
                PathPolicy.validateWorkdir credentials.deniedPaths root h.directory |> ok
                SessionTemp.prepare root h.context.session |> ok |> ignore
                Expect.isFalse (List.contains "/dev/null" credentials.deniedPaths) "only the links are denied"
                Expect.equal credentials.masks [ CredentialMask.Directory h.sessionDirectory ] "only data is masked"

                let permissions =
                    {
                        worktreeRoot = None
                        directory = Some h.directory
                        sessionDirectory = h.sessionDirectory
                        readablePaths = []
                        home = h.directory
                        extraDirs = []
                        readOnlyExtraPaths = []
                        deniedPaths = credentials.deniedPaths
                        projectMemory = None
                        protectedPaths = credentials.deniedPaths
                    }

                for name in [ ".npmrc"; ".netrc" ] do
                    let path = Path.Combine(h.directory, name)
                    Expect.contains credentials.deniedPaths path "literal credential path"
                    let arguments = args (TestJson.objectValue [ "path", box path ])
                    let target = Composition.readFile.target (scope h) arguments |> ok
                    Expect.equal target (Target.Path "/dev/null") "resolved read target"

                    let subject =
                        {
                            tool = "read"
                            effect = ToolEffect.ReadOnly
                            target = target
                        }

                    Expect.equal
                        (Permissions.decide
                            PermissionMode.Default
                            EscalationPolicy.Auto
                            Permissions.empty
                            permissions
                            subject)
                        Decision.Ask
                        "protected reads skip the classifier"

                let pipe = Path.Combine(h.directory, "pipe")
                Expect.equal (Fifo.create (pipe, 0o600u)) 0 "FIFO created"
                File.CreateSymbolicLink(Path.Combine(h.directory, ".pypirc"), pipe) |> ignore

                Expect.equal
                    (PathPolicy.credentials h.directory h.sessionDirectory)
                    (Error $"Unsupported protected path type: {pipe}")
                    "other special files are still refused"
            }

        fileCase "credential aliases stay denied under a writable home and only existing targets are mounted"
        <| fun h ->
            task {
                let home name = Path.Combine(h.directory, name)
                let ssh = Directory.CreateDirectory(home "keys").FullName
                let child = Directory.CreateDirectory(Path.Combine(ssh, "sub")).FullName
                let netrc = home "login"
                File.WriteAllText(netrc, "fixture")
                Directory.CreateSymbolicLink(home ".ssh", "keys") |> ignore
                File.CreateSymbolicLink(home ".netrc", "login") |> ignore

                for path in [ ".docker"; ".config" ] do
                    Directory.CreateDirectory(home path) |> ignore

                let credentials = PathPolicy.credentials h.directory h.sessionDirectory |> ok

                let denied =
                    [
                        h.sessionDirectory
                        ssh
                        netrc
                        for path in
                            [
                                ".ssh"
                                ".aws"
                                ".gnupg"
                                ".kube"
                                ".docker/config.json"
                                ".netrc"
                                ".npmrc"
                                ".pypirc"
                                ".config/gh"
                            ] do
                            home path
                    ]

                Expect.equal (set credentials.deniedPaths) (set denied) "literal, missing, and canonical paths"

                Expect.equal
                    (set credentials.masks)
                    (set
                        [
                            CredentialMask.Directory h.sessionDirectory
                            CredentialMask.Directory ssh
                            CredentialMask.File netrc
                        ])
                    "only existing targets"

                for invalid in [ ""; "relative-home" ] do
                    Expect.equal
                        (PathPolicy.credentials invalid h.sessionDirectory |> ok).deniedPaths
                        [ h.sessionDirectory ]
                        "no relative HOME entries"

                let policy workdir extras =
                    Sandbox.policy
                        h.directory
                        (ShellAccess.Workspace NetworkAccess.Offline)
                        h.sessionDirectory
                        workdir
                        h.context.session
                        (None, [])
                        extras

                for path in [ h.sessionDirectory; home ".ssh"; ssh; child ] do
                    Expect.isError (policy path []) "workdir may not enter a denied path"

                    for access in [ WorkspaceAccess.ReadOnly; WorkspaceAccess.ReadWrite ] do
                        Expect.isError
                            (policy h.directory [ { path = path; access = access } ])
                            "deny even a read-only extra"

                let accepted = policy h.directory [] |> requireOk "home is a legal workspace"
                let rules = (Sandbox.seatbeltProfile accepted).Split('\n')

                for path in denied do
                    Expect.contains rules $"(deny file-read* file-write* (subpath \"%s{path}\"))" "no credential access"

                    Expect.contains
                        rules
                        $"(deny network-outbound (remote unix-socket (subpath \"%s{path}\")))"
                        "no credential socket"

                let args = Sandbox.bubblewrapArguments accepted []
                let mounts = List.windowed 3 args

                Expect.contains
                    (List.windowed 4 args)
                    [ "--tmpfs"; ssh; "--remount-ro"; ssh ]
                    "hide credential directory"

                Expect.contains mounts [ "--ro-bind"; "/dev/null"; netrc ] "replace credential file"

                for path in [ home ".docker"; home ".config" ] do
                    Expect.contains mounts [ "--bind"; path; path ] "preserve the parent"

                    Expect.contains
                        rules
                        $"(deny file-write-unlink (require-all (vnode-type DIRECTORY) (literal \"%s{path}\")))"
                        "cannot move the parent"

                let nested = Path.Combine(ssh, "token")
                File.WriteAllText(nested, "fixture")
                File.CreateSymbolicLink(home ".npmrc", nested) |> ignore
                let updated = PathPolicy.credentials h.directory h.sessionDirectory |> ok
                Expect.contains updated.deniedPaths nested "nested credential remains denied"
                Expect.equal updated.masks credentials.masks "no file bind inside a masked directory"
            }

        fileCase "readable package roots are canonical, existing and disjoint from credentials"
        <| fun h ->
            task {
                let home path = Path.Combine(h.directory, path)
                let packages = [ ".nuget/packages"; ".cargo/registry/src"; ".rustup"; ".dotnet" ]

                let system =
                    [ "/usr"; "/opt" ]
                    |> List.filter Directory.Exists
                    |> List.map (HostFilePath.resolveRealPath >> ok)

                let readable denied =
                    PathPolicy.readablePaths h.directory denied |> set

                Expect.equal (readable []) (set system) "nonexistent sources never widen the scope"

                for name in packages do
                    Directory.CreateDirectory(home name) |> ignore

                Expect.equal (readable []) (set (system @ List.map home packages)) "system and source trees"
                Directory.Delete(home ".dotnet")
                Directory.CreateSymbolicLink(home ".dotnet", ".ssh") |> ignore
                Directory.CreateDirectory(home ".ssh") |> ignore
                File.CreateSymbolicLink(home ".netrc", ".rustup/account") |> ignore

                let denied =
                    (PathPolicy.credentials h.directory h.sessionDirectory |> ok).deniedPaths

                Expect.equal
                    (readable denied)
                    (set (system @ [ home ".nuget/packages"; home ".cargo/registry/src" ]))
                    "exclude both aliases and ancestors of secrets"

                if OperatingSystem.IsLinux() then
                    for name, target in [ ".nuget/packages", "/tmp"; ".cargo/registry/src", "/run"; ".rustup", "/" ] do
                        Directory.Delete(home name)
                        Directory.CreateSymbolicLink(home name, target) |> ignore

                    Expect.equal (readable denied) (set system) "a package link cannot reopen a private mount"
            }

        fileCase "Bubblewrap masks exposed host roots and leaves unrelated paths out of private tmp"
        <| fun h ->
            task {
                let worktrees =
                    Directory.CreateDirectory(Path.Combine(h.directory, "trees")).FullName

                let data = Directory.CreateDirectory(Path.Combine(h.directory, "data")).FullName
                let temp = SessionTemp.root data |> ok

                let policy work =
                    Sandbox.policy
                        ""
                        (ShellAccess.Workspace NetworkAccess.Offline)
                        data
                        work
                        h.context.session
                        (Some worktrees, [])
                        []
                    |> ok

                let exposed = policy h.directory
                let masks = Sandbox.bubblewrapArguments exposed [] |> List.windowed 4

                for path in [ worktrees; data; temp ] do
                    Expect.contains masks [ "--tmpfs"; path; "--remount-ro"; path ] "exposed host root is hidden"

                if HostFilePath.within "/tmp" h.directory then
                    let hidden = Sandbox.bubblewrapArguments (policy h.sessionDirectory) []

                    for path in [ worktrees; data; temp ] do
                        Expect.isFalse (List.contains path hidden) "already hidden by private /tmp"
            }

        fileCase "a literal /tmp workspace keeps its grant and uses the Session host path for scratch"
        <| fun h ->
            task {
                if OperatingSystem.IsLinux() then
                    let sandbox = Sandbox.requireLinux Some "" h.sessionDirectory |> ok

                    let plan =
                        ExecutionEnvironment.sandboxed
                            sandbox
                            (ShellAccess.Workspace NetworkAccess.Offline)
                            (Set.empty, Set.empty)
                            "/tmp"
                            h.context.session
                            (None, [])
                            []
                            "true"
                        |> ok

                    let root = SessionTemp.root h.sessionDirectory |> ok
                    let scratch = Path.Combine(root, "session")

                    for name in [ "TMPDIR"; "TMP"; "TEMP" ] do
                        Expect.contains plan.additionalEnvironment (name, scratch) "host path fallback"

                    let extra =
                        { sandboxFixture (ShellAccess.Workspace NetworkAccess.Offline) "/project" "/data" with
                            tempDirectory = Some scratch
                            tempRoot = root
                            extraReadWriteDirs = [ "/tmp" ]
                        }

                    for args in [ plan.arguments; Sandbox.bubblewrapArguments extra [] ] do
                        Expect.contains
                            (List.windowed 3 args)
                            [ "--bind"; "/tmp"; "/tmp" ]
                            "writable grant stays visible"

                        Expect.contains
                            (List.windowed 7 args)
                            [ "--tmpfs"; root; "--bind"; scratch; scratch; "--remount-ro"; root ]
                            "mask peer directories and reopen only caller"
            }

        testCase "Bubblewrap binds private tmp before reopening read-only grants and seals it last"
        <| fun () ->
            for access in [ ShellAccess.ReadOnly; ShellAccess.ReviewWorktree ] do
                let policy =
                    { sandboxFixture access "/tmp/work" "/tmp/data" with
                        extraReadOnlyDirs = [ "/tmp/extra" ]
                    }

                let args = Sandbox.bubblewrapArguments policy []

                let index entries =
                    args |> List.windowed (List.length entries) |> List.findIndex ((=) entries)

                for grant in [ "/tmp/work"; "/tmp/extra" ] do
                    let bind = index [ "--ro-bind"; grant; grant ]
                    Expect.isLessThan (index [ "--tmpfs"; "/tmp" ]) bind "private /tmp precedes grants"
                    Expect.isLessThan bind (index [ "--remount-ro"; "/tmp" ]) "seal after grants"

                Expect.isFalse (List.contains "/tmp/data" args) "no redundant mask"

        testCase "bubblewrap mounts writable paths before nested read-only paths"
        <| fun () ->
            let policy =
                { sandboxFixture (ShellAccess.Workspace NetworkAccess.Offline) "/project space" "/project space/state" with
                    readOnlyPaths = [ "/project space/.git/hooks" ]
                }

            Expect.equal
                (Sandbox.bubblewrapArguments policy [ "/bin/bash"; "-c"; "echo ok" ])
                [
                    "--ro-bind"
                    "/"
                    "/"
                    "--bind"
                    "/fixture-temp-root/session"
                    "/tmp"
                    "--tmpfs"
                    "/run"
                    "--bind"
                    "/project space"
                    "/project space"
                    "--bind"
                    "/project space/.git"
                    "/project space/.git"
                    "--dev"
                    "/dev"
                    "--proc"
                    "/proc"
                    "--unshare-net"
                    "--unshare-ipc"
                    "--seccomp"
                    "3"
                    "--ro-bind"
                    "/project space/.git/hooks"
                    "/project space/.git/hooks"
                    "--tmpfs"
                    "/project space/state"
                    "--remount-ro"
                    "/project space/state"
                    "--remount-ro"
                    "/run"
                    "--chdir"
                    "/project space"
                    "--new-session"
                    "--die-with-parent"
                    "--unshare-pid"
                    "--"
                    "/bin/bash"
                    "-c"
                    "echo ok"
                ]
                "the argument vector preserves each path and command"

        testCase "Seatbelt escapes paths and denies writes to nested protected paths"
        <| fun () ->
            let policy =
                { sandboxFixture
                      (ShellAccess.Workspace NetworkAccess.Offline)
                      "/project with \"quotes\" and \\slash"
                      "/project with \"quotes\" and \\slash/state" with
                    tempRoot = "/private/var/temp"
                    tempDirectory = Some "/private/var/temp/session"
                    readOnlyPaths = [ "/project/.git/hooks" ]
                }

            let expected =
                [
                    "(version 1)"
                    "(allow default)"
                    "(deny file-write*)"
                    "(deny network*)"
                    """(allow network-bind (local ip "localhost:*"))"""
                    """(allow network-inbound (local ip "localhost:*"))"""
                    """(allow network-outbound (remote ip "localhost:*"))"""
                    "(allow system-socket (socket-domain AF_UNIX))"
                    """(allow network-bind (local unix-socket (subpath "/private/var/temp/session")))"""
                    """(allow network-outbound (remote unix-socket (subpath "/private/var/temp/session")))"""
                    """(allow file-write* (subpath "/project with \"quotes\" and \\slash") (literal "/dev/null"))"""
                    """(deny file-read* file-write* (subpath "/private/var/temp"))"""
                    """(allow file-read-metadata (literal "/private/var/temp"))"""
                    """(allow file-read* file-write* (subpath "/private/var/temp/session"))"""
                    """(deny file-write* (subpath "/project/.git/hooks"))"""
                    """(deny file-write-unlink (literal "/project/.git/hooks"))"""
                    """(deny file-read* file-write* (subpath "/project with \"quotes\" and \\slash/state"))"""
                    """(deny network-outbound (remote unix-socket (subpath "/project with \"quotes\" and \\slash/state")))"""
                ]
                |> String.concat "\n"

            Expect.equal (Sandbox.seatbeltProfile policy) expected "the full profile preserves rule order and escaping"

        testCase "read-only Seatbelt permits writes only to the null device"
        <| fun () ->
            let policy = sandboxFixture ShellAccess.ReadOnly "/project" "/project/state"

            let rules = (Sandbox.seatbeltProfile policy).Split('\n')
            let writes = rules |> Array.filter (fun rule -> rule.Contains "file-write")

            Expect.sequenceEqual
                writes
                [
                    "(deny file-write*)"
                    """(allow file-write-data (literal "/dev/null"))"""
                    """(deny file-read* file-write* (subpath "/fixture-temp-root"))"""
                    """(deny file-read* file-write* (subpath "/project/state"))"""
                ]
                "write exceptions follow the blanket deny and leave nested data protected"

        fileCase "Seatbelt masks a future worktree root before the first checkout"
        <| fun h ->
            task {
                let root = Path.Combine(h.directory, "trees")
                Expect.isFalse (Directory.Exists root) "root has not been acquired"

                let policy =
                    { sandboxFixture (ShellAccess.Workspace NetworkAccess.Offline) h.directory h.sessionDirectory with
                        worktreeRoot = Some root
                    }

                let rules = (Sandbox.seatbeltProfile policy).Split('\n')
                let metadata = $"(allow file-read-metadata (literal \"%s{root}\"))"

                Expect.contains
                    rules
                    $"(deny file-read* file-write* (subpath \"%s{root}\"))"
                    "future checkouts are hidden"

                Expect.isFalse (Array.contains metadata rules) "unrelated shells cannot stat the root"

                let peer =
                    { policy with
                        allowedReadWorktrees = [ Path.Combine(root, "peer") ]
                    }

                Expect.contains
                    ((Sandbox.seatbeltProfile peer).Split('\n'))
                    metadata
                    "an authorized peer requires traversal"
            }

        fileCase "review Seatbelt allows shell startup and traversal while hiding foreign worktrees"
        <| fun h ->
            task {
                let root = Directory.CreateDirectory(Path.Combine(h.directory, "trees")).FullName
                let own = Path.Combine(root, "reviews", "own")
                let peer = Path.Combine(root, "writers", "peer")
                let data = Path.Combine(own, "state")

                let policy =
                    { sandboxFixture ShellAccess.ReviewWorktree own data with
                        worktreeRoot = Some root
                        allowedReadWorktrees = [ own; peer ]
                    }

                let read path =
                    $"(allow file-read* (subpath \"%s{path}\"))"

                let metadata path =
                    $"(allow file-read-metadata (literal \"%s{path}\"))"

                let deny path =
                    $"(deny file-read* file-write* (subpath \"%s{path}\"))"

                let rules =
                    (Sandbox.seatbeltProfile policy).Split('\n')
                    |> Array.filter (fun rule -> rule.Contains "file-read" || rule.Contains "file-write")

                let mask = rules |> Array.findIndex ((=) (deny root))
                let maskTemp = rules |> Array.findIndex ((=) (deny policy.tempRoot))

                Expect.sequenceEqual
                    rules[..mask]
                    [
                        "(deny file-write*)"
                        "(deny file-read*)"
                        for path in [ "/System"; "/usr"; "/bin"; "/sbin"; "/Library/Apple"; "/dev"; own ] do
                            read path
                        """(allow file-read* (literal "/") (literal "/private/var/select/sh"))"""
                        """(allow file-read-metadata (literal "/var") (literal "/private") (literal "/private/var") (literal "/private/var/select"))"""
                        """(allow file-write-data (literal "/dev/null"))"""
                        deny root
                    ]
                    "shell startup and null-device exceptions precede the worktree mask"

                let ancestorMetadata =
                    DirectoryInfo root
                    |> Seq.unfold (fun (dir: DirectoryInfo) ->
                        match dir.Parent with
                        | null -> None
                        | parent -> Some(metadata dir.FullName, parent))

                let grants =
                    [
                        yield! ancestorMetadata
                        metadata (Path.Combine(root, "reviews"))
                        metadata (Path.Combine(root, "writers"))
                        read own
                        read peer
                    ]

                Expect.equal
                    (set rules[mask + 1 .. maskTemp - 1])
                    (set grants)
                    "only ancestor metadata and authorized checkout reads"

                Expect.sequenceEqual
                    rules[maskTemp..]
                    [ deny policy.tempRoot; deny data ]
                    "temp and nested data stay hidden"
            }

        fileCase "shell sandboxes hide the managed root and reopen just the owned and authorized worktrees"
        <| fun h ->
            task {
                let root = Directory.CreateDirectory(Path.Combine(h.directory, "trees")).FullName

                let own, peer, foreign =
                    Path.Combine(root, "own"), Path.Combine(root, "peer"), Path.Combine(root, "foreign")

                let git = Path.Combine(own, ".git")

                let policy =
                    { sandboxFixture ShellAccess.ChildWorkspace own h.sessionDirectory with
                        worktreeRoot = Some root
                        allowedReadWorktrees = [ peer; own ]
                        readOnlyPaths = [ git ]
                    }

                let args = Sandbox.bubblewrapArguments policy []

                let index xs =
                    args |> List.windowed (List.length xs) |> List.findIndex ((=) xs)

                let mask = index [ "--tmpfs"; root ]
                let ownMount = index [ "--bind"; own; own ]
                let peerMount = index [ "--ro-bind-try"; peer; peer ]
                Expect.isLessThan mask ownMount "hide root before binding owner"
                Expect.isLessThan mask peerMount "hide root before binding peer"
                Expect.isLessThan ownMount (index [ "--ro-bind"; git; git ]) "owner Git pointer read-only"

                Expect.isGreaterThan
                    (index [ "--remount-ro"; root ])
                    peerMount
                    "root sealed after creating mount points"

                Expect.isFalse (args |> List.contains foreign) "foreign checkout hidden"
                let profile = Sandbox.seatbeltProfile policy

                let pos (rule: string) =
                    Expect.stringContains profile rule "Seatbelt rule"
                    profile.IndexOf(rule, StringComparison.Ordinal)

                let deny = pos $"(deny file-read* file-write* (subpath \"%s{root}\"))"

                Expect.isLessThan
                    deny
                    (pos $"(allow file-read-metadata (literal \"%s{root}\"))")
                    "owner can traverse root"

                Expect.isLessThan deny (pos $"(allow file-read* (subpath \"%s{peer}\"))") "read-only peer"
                let owner = pos $"(allow file-read* file-write* (subpath \"%s{own}\"))"
                Expect.isLessThan deny owner "writable owner"
                Expect.isLessThan owner (pos $"(deny file-write* (subpath \"%s{git}\"))") "protected Git pointer"
                Expect.isFalse (profile.Contains foreign) "no foreign exception"
            }

        testCase "Linux refuses activation when bubblewrap is unavailable"
        <| fun () ->
            let tried = ResizeArray<string>()

            let missing path =
                tried.Add path
                None

            let activation = Sandbox.requireLinux missing "" "/state"
            Expect.sequenceEqual tried [ "/usr/bin/bwrap"; "/bin/bwrap" ] "only trusted system locations"

            Expect.equal
                (Result.map ignore activation)
                (Error
                    "bubblewrap (bwrap) is required on Linux and WSL2. Install it (for example: sudo apt install bubblewrap) and restart Galatea.")
                "activation requires an install"

        fileCase "the sandbox resolves workspace and data links before deriving the private temp directory"
        <| fun h ->
            task {
                let root = (Directory.GetParent h.directory |> nonNull).FullName

                let actualHooks =
                    Directory.CreateDirectory(Path.Combine(h.directory, ".git", "hooks")).FullName

                let workLink = Path.Combine(root, "work-link")
                let dataLink = Path.Combine(h.directory, "data-link")
                let state = Directory.CreateDirectory(Path.Combine(root, "state")).FullName
                let config = Path.Combine(h.directory, ".git", "config")
                File.WriteAllText(config, "[core]")

                Directory.CreateSymbolicLink(workLink, "work") |> ignore
                Directory.CreateSymbolicLink(dataLink, "../state") |> ignore

                let policy =
                    Sandbox.policy
                        ""
                        (ShellAccess.Workspace NetworkAccess.Offline)
                        dataLink
                        workLink
                        h.context.session
                        (None, [])
                        []
                    |> requireOk "sandbox for symlinked paths"

                Expect.equal policy.workdir h.directory "canonical workspace"
                Expect.equal policy.tempRoot (state + "-tmp") "temp follows canonical data"
                Expect.equal policy.tempDirectory (Some(Path.Combine(state + "-tmp", "session"))) "Session owns temp"
                Expect.equal (set policy.credentials.deniedPaths) (set [ state; dataLink ]) "both data spellings"
                Expect.equal policy.credentials.masks [ CredentialMask.Directory state ] "only canonical mount"
                Expect.equal (set policy.readOnlyPaths) (set [ actualHooks; config ]) "both Git entries"
                Expect.isEmpty policy.readOnlyAliases "no Git aliases"
                Expect.equal policy.worktreeRoot None "no managed root"
                Expect.isEmpty policy.allowedReadWorktrees "no peer grants"
                Expect.isEmpty policy.extraReadOnlyDirs "no extra read grants"
                Expect.isEmpty policy.extraReadWriteDirs "no extra write grants"
                Expect.equal policy.access (ShellAccess.Workspace NetworkAccess.Offline) "offline"
            }

        fileCase "writable sandbox roots refuse literal Git symlinks including dangling links"
        <| fun h ->
            task {
                let root = (Directory.GetParent h.directory |> nonNull).FullName
                let target = Directory.CreateDirectory(Path.Combine(root, "target")).FullName

                for asExtra in [ false; true ] do
                    for relative in [ ".git"; Path.Combine(".git", "hooks"); Path.Combine(".git", "config") ] do
                        for destination in [ target; Path.Combine(target, "missing") ] do
                            let workspace = Directory.CreateTempSubdirectory("gt-git-links-")

                            try
                                let directory =
                                    HostFilePath.resolveRealPath workspace.FullName
                                    |> requireOk "canonical sandbox root"

                                let link = Path.Combine(directory, relative)
                                Directory.CreateDirectory(Path.GetDirectoryName link |> nonNull) |> ignore
                                Directory.CreateSymbolicLink(link, destination) |> ignore

                                let workdir, extras =
                                    if asExtra then
                                        h.directory,
                                        [
                                            {
                                                path = directory
                                                access = WorkspaceAccess.ReadWrite
                                            }
                                        ]
                                    else
                                        directory, []

                                let policy =
                                    Sandbox.policy
                                        ""
                                        (ShellAccess.Workspace NetworkAccess.Offline)
                                        h.sessionDirectory
                                        workdir
                                        h.context.session
                                        (None, [])
                                        extras

                                match policy with
                                | Error reason ->
                                    Expect.stringContains reason "symbolic link" "specific refusal"
                                    Expect.stringContains reason link "the literal link is identified"
                                | Ok _ -> failtestf "Accepted a writable root containing the Git link %s" link
                            finally
                                workspace.Delete true
            }

        fileCase "Git policy protects incomplete metadata and preserves ordinary non-Git roots"
        <| fun h ->
            task {
                let root = (Directory.GetParent h.directory |> nonNull).FullName
                let extra = Directory.CreateDirectory(Path.Combine(root, "extra")).FullName
                let mainGit = Path.Combine(h.directory, ".git")
                let extraGit = Path.Combine(extra, ".git")

                let policy () =
                    Sandbox.policy
                        ""
                        (ShellAccess.Workspace NetworkAccess.Offline)
                        h.sessionDirectory
                        h.directory
                        h.context.session
                        (None, [])
                        [
                            {
                                path = extra
                                access = WorkspaceAccess.ReadWrite
                            }
                        ]
                    |> requireOk "accepted sandbox policy"

                let absent = policy ()
                Expect.isEmpty absent.readOnlyPaths "absent Git entries have no mounts"

                let absentRules = (Sandbox.seatbeltProfile absent).Split('\n')
                let absentArguments = Sandbox.bubblewrapArguments absent []

                let entries =
                    [
                        for git in [ mainGit; extraGit ] do
                            Path.Combine(git, "hooks")
                            Path.Combine(git, "config")
                    ]

                Expect.equal (set absent.readOnlyAliases) (set entries) "missing entries stay protected"

                for path in entries do
                    Expect.contains
                        absentRules
                        $"(deny file-write* (subpath \"%s{path}\"))"
                        "Seatbelt denies the literal Git path"

                    Expect.contains absentRules $"(deny file-write-unlink (literal \"%s{path}\"))" "no replacement"
                    Expect.isFalse (List.contains path absentArguments) "Bubblewrap omits missing source paths"

                Expect.isFalse (Directory.Exists mainGit || Directory.Exists extraGit) "policy leaves the disk as-is"

                for git in [ mainGit; extraGit ] do
                    Directory.CreateDirectory git |> ignore

                let actual = policy ()
                Expect.equal actual.readOnlyPaths [ mainGit; extraGit ] "protect the existing metadata directories"

                let mounts = Sandbox.bubblewrapArguments actual [] |> List.windowed 3
                let rules = (Sandbox.seatbeltProfile actual).Split('\n')

                for git in actual.readOnlyPaths do
                    Expect.contains mounts [ "--ro-bind"; git; git ] "Bubblewrap protects the existing parent"
                    Expect.contains rules $"(deny file-write* (subpath \"%s{git}\"))" "Seatbelt protects the parent"

                Directory.CreateDirectory(Path.Combine(mainGit, "hooks")) |> ignore
                File.WriteAllText(Path.Combine(extraGit, "config"), "")

                Expect.equal
                    (policy ()).readOnlyPaths
                    [ mainGit; extraGit ]
                    "either missing entry protects all metadata"

                File.WriteAllText(Path.Combine(mainGit, "config"), "")
                Directory.CreateDirectory(Path.Combine(extraGit, "hooks")) |> ignore
                let complete = policy ()
                Expect.equal (set complete.readOnlyPaths) (set entries) "only hooks and config are read-only"
                let mounts = Sandbox.bubblewrapArguments complete [] |> List.windowed 3
                let rules = (Sandbox.seatbeltProfile complete).Split('\n')

                for path in entries do
                    Expect.contains mounts [ "--ro-bind"; path; path ] "Git entry is read-only"
                    Expect.contains rules $"(deny file-write* (subpath \"%s{path}\"))" "no direct writes"
                    Expect.contains rules $"(deny file-write-unlink (literal \"%s{path}\"))" "no atomic rename"

                for git in [ mainGit; extraGit ] do
                    Expect.contains mounts [ "--bind"; git; git ] "metadata remains writable and cannot move"

                    Expect.contains
                        rules
                        $"(deny file-write-unlink (require-all (vnode-type DIRECTORY) (literal \"%s{git}\")))"
                        "Git parent cannot move"
            }

        fileCase "Git policy rejects overlaps on either side of a protected mount"
        <| fun h ->
            task {
                let root = (Directory.GetParent h.directory |> nonNull).FullName
                let git = Directory.CreateDirectory(Path.Combine(h.directory, ".git")).FullName
                let stateInsideGit = Directory.CreateDirectory(Path.Combine(git, "data")).FullName

                let worktreesInsideGit =
                    Directory.CreateDirectory(Path.Combine(git, "trees")).FullName

                let alternate = Directory.CreateDirectory(Path.Combine(root, "extra")).FullName

                let alternateGit =
                    Directory.CreateDirectory(Path.Combine(alternate, ".git")).FullName

                let alternateHooks = Path.Combine(alternateGit, "hooks")

                let realHooks =
                    Directory.CreateDirectory(Path.Combine(h.sessionDirectory, "hooks")).FullName

                Directory.CreateSymbolicLink(alternateHooks, realHooks) |> ignore

                let policy data worktrees extras =
                    Sandbox.policy
                        ""
                        (ShellAccess.Workspace NetworkAccess.Offline)
                        data
                        h.directory
                        h.context.session
                        worktrees
                        extras

                let extras =
                    [
                        {
                            path = alternate
                            access = WorkspaceAccess.ReadOnly
                        }
                    ]

                Expect.isError (policy stateInsideGit (None, []) []) "Git contains the data mount"
                Expect.isError (policy h.sessionDirectory (None, []) extras) "data contains the resolved Git path"

                Expect.isError
                    (policy h.sessionDirectory (Some worktreesInsideGit, []) [])
                    "Git contains a managed worktree mount"

                Expect.isError
                    (policy alternateGit (Some root, []) [])
                    "an unopened worktree mask contains the main Git path"

                let actual =
                    policy alternateGit (Some root, [ h.directory ]) []
                    |> requireOk "the authorized checkout is reopened inside the mask"

                Expect.equal actual.readOnlyPaths [ git ] "the reopened checkout remains protected"
            }

        fileCase "read-only Git links retain deny rules and review worktrees avoid external binds"
        <| fun h ->
            task {
                let root = (Directory.GetParent h.directory |> nonNull).FullName
                let extra = Directory.CreateDirectory(Path.Combine(root, "extra")).FullName
                let nested = Directory.CreateDirectory(Path.Combine(extra, "nested")).FullName
                let literal = Path.Combine(nested, ".git")

                let actual =
                    Directory.CreateDirectory(Path.Combine(h.directory, "metadata")).FullName

                Directory.CreateSymbolicLink(literal, actual) |> ignore

                let grant access path = { path = path; access = access }

                let extras =
                    [ grant WorkspaceAccess.ReadOnly extra; grant WorkspaceAccess.ReadWrite nested ]

                let policy access workdir extras =
                    Sandbox.policy "" access h.sessionDirectory workdir h.context.session (None, []) extras
                    |> requireOk "read-only Git link"

                let policy = policy (ShellAccess.Workspace NetworkAccess.Offline) h.directory extras
                Expect.equal policy.readOnlyPaths [ actual ] "Bubblewrap only mounts the resolved target"
                Expect.contains policy.readOnlyAliases literal "the policy records the literal read-only entry"
                let rules = (Sandbox.seatbeltProfile policy).Split('\n')

                for path in [ actual; literal ] do
                    Expect.contains
                        rules
                        $"(deny file-write* (subpath \"%s{path}\"))"
                        "Seatbelt protects both spellings"

                let review =
                    Sandbox.policy
                        ""
                        ShellAccess.ReviewWorktree
                        h.sessionDirectory
                        nested
                        h.context.session
                        (None, [])
                        []
                    |> requireOk "read-only review worktree"

                Expect.isFalse
                    (Sandbox.bubblewrapArguments review [] |> List.contains actual)
                    "worktree reviews keep external metadata out of their read view"

                let git = Directory.CreateDirectory(Path.Combine(extra, ".git")).FullName
                let config = Path.Combine(git, "config")
                let hooks = Path.Combine(git, "hooks")
                let target = Path.Combine(h.directory, "external-config")
                let dangling = Path.Combine(h.directory, "external-hooks")
                File.WriteAllText(target, "")
                File.CreateSymbolicLink(config, target) |> ignore
                Directory.CreateSymbolicLink(hooks, dangling) |> ignore

                let current =
                    Sandbox.policy
                        ""
                        (ShellAccess.Workspace NetworkAccess.Offline)
                        h.sessionDirectory
                        h.directory
                        h.context.session
                        (None, [])
                        extras
                    |> ok

                let args = Sandbox.bubblewrapArguments current []
                Expect.contains (List.windowed 3 args) [ "--ro-bind"; target; target ] "protect read-only config target"
                Expect.isFalse (List.contains dangling args) "do not reopen missing targets"
                let rules = (Sandbox.seatbeltProfile current).Split('\n')

                for path in [ config; target; hooks; dangling ] do
                    Expect.contains rules $"(deny file-write* (subpath \"%s{path}\"))" "read-only target and spelling"
                    Expect.contains rules $"(deny file-write-unlink (literal \"%s{path}\"))" "no atomic replacement"
            }

        fileCase "extra directory bindings reject relocated paths and protected roots"
        <| fun h ->
            task {
                let root =
                    (Directory.GetParent h.directory |> nonNull).FullName
                    |> HostFilePath.resolveRealPath
                    |> requireOk "canonical fixture root"

                let managed = Directory.CreateDirectory(Path.Combine(root, "trees")).FullName
                let extra = Directory.CreateDirectory(Path.Combine(root, "extra")).FullName
                let alias = Path.Combine(root, "alias")
                Directory.CreateSymbolicLink(alias, extra) |> ignore

                let policy path =
                    Sandbox.policy
                        ""
                        (ShellAccess.Workspace NetworkAccess.Offline)
                        h.sessionDirectory
                        h.directory
                        h.context.session
                        (Some managed, [])
                        [
                            {
                                path = path
                                access = WorkspaceAccess.ReadWrite
                            }
                        ]

                let tempRoot = SessionTemp.root h.sessionDirectory |> ok
                let scratch = SessionTemp.prepare tempRoot (SessionId "other") |> ok

                for path in
                    [ alias; root; managed; h.sessionDirectory; tempRoot; scratch ]
                    @ PathPolicy.reservedMountPaths do
                    Expect.isError (policy path) $"refuse unsafe binding %s{path}"

                let valid = policy extra |> requireOk "unchanged bound directory"
                Expect.equal valid.extraReadWriteDirs [ extra ] "canonical binding is writable"
            }

        testCase "offline Bubblewrap reopens only explicitly granted extra directories under run"
        <| fun () ->
            let extra = "/run/galatea-fixture/grant"
            let hidden = "/run/galatea-fixture/hidden"

            let policy =
                { sandboxFixture (ShellAccess.Workspace NetworkAccess.Offline) "/project" "/state" with
                    extraReadWriteDirs = [ extra ]
                    readOnlyPaths = [ hidden ]
                }

            let arguments = Sandbox.bubblewrapArguments policy []

            let index args =
                arguments |> List.windowed (List.length args) |> List.findIndex ((=) args)

            let grant = index [ "--bind"; extra; extra ]
            Expect.isLessThan (index [ "--tmpfs"; "/run" ]) grant "the extra bind follows the run mask"
            Expect.isLessThan grant (index [ "--remount-ro"; "/run" ]) "run is sealed after reopening the grant"

            Expect.isFalse (List.contains hidden arguments) "no other paths under run are reopened"

        testCase "Seatbelt applies nested read-only extra grants after writable grants"
        <| fun () ->
            let policy =
                { sandboxFixture (ShellAccess.Workspace NetworkAccess.Offline) "/project" "/state" with
                    extraReadOnlyDirs = [ "/extra/nested/readonly" ]
                    extraReadWriteDirs = [ "/extra" ]
                    readOnlyPaths = [ "/extra/.git/hooks" ]
                }

            let rules = (Sandbox.seatbeltProfile policy).Split('\n')
            let index text = rules |> Array.findIndex ((=) text)

            let write =
                index """(allow file-write* (subpath "/project") (subpath "/extra") (literal "/dev/null"))"""

            for path in [ "/extra/nested/readonly"; "/extra/.git/hooks" ] do
                Expect.isLessThan write (index $"(deny file-write* (subpath \"%s{path}\"))") "read-only override"

            Expect.contains
                rules
                """(deny file-write-unlink (require-all (vnode-type DIRECTORY) (literal "/extra/nested")))"""
                "the parent of the read-only directory cannot be moved"

        testCase "Bubblewrap preserves the outer parent of nested read-only mounts"
        <| fun () ->
            let policy =
                { sandboxFixture (ShellAccess.Workspace NetworkAccess.Offline) "/project" "/state" with
                    extraReadOnlyDirs = [ "/project/docs/readonly"; "/project/docs/readonly/deeper/leaf" ]
                }

            let mounts = Sandbox.bubblewrapArguments policy [] |> List.windowed 3
            let bind path = [ "--bind"; path; path ]
            Expect.contains mounts (bind "/project/docs") "the outer parent cannot be moved"

            for path in [ "/project/docs/readonly"; "/project/docs/readonly/deeper" ] do
                Expect.isFalse (List.contains (bind path) mounts) "the read-only mount already protects its subtree"

        fileCase "model instructions render effective extra directory permissions after the working directory"
        <| fun h ->
            task {
                let settings =
                    { h.context.settings with
                        workspace = Workspace.Dir(h.directory, WorkspaceAccess.ReadWrite)
                        extraDirs =
                            [
                                {
                                    path = "/extra"
                                    access = WorkspaceAccess.ReadWrite
                                }
                            ]
                    }

                let prompt settings =
                    InstructionKey.create settings Set.empty
                    |> AgentInstructions.buildKey h.sessionDirectory

                let expected =
                    $"Working directory: %s{h.directory}\n\nAdditional directories:\n- /extra"

                Expect.stringContains
                    (prompt settings)
                    (expected + " (read-write)")
                    "normal mode reports the writable grant"

                Expect.stringContains
                    (prompt
                        { settings with
                            mode = PermissionMode.Plan
                        })
                    (expected + " (read-only)")
                    "the instruction key uses the attenuated Plan grant"
            }

        fileCase "a Session without a workspace cannot resolve file targets"
        <| fun h ->
            task {
                for path in [ "relative.txt"; Path.Combine(h.directory, "absolute.txt") ] do
                    Expect.isError (ToolPaths.resolve None path) "a file target requires a workspace"
            }
    ]

let private patchTests =
    [
        testCase "apply_patch uses exact sequential anchors and real line ranges"
        <| fun () ->
            let source = "\uFEFFfirst\r\nsame\r\npivot\r\nsame\r\nlast"

            let patch =
                "@@ -77,99 +1,2 @@\n first\n+more\n same\n pivot\n@@ tail\n-same\n+other\n last\n\\ No newline at end of file\n"

            let text, diff = ApplyPatchTool.update "file" source patch |> ok
            Expect.equal text "\uFEFFfirst\r\nmore\r\nsame\r\npivot\r\nother\r\nlast" "BOM, CRLF and bare EOF"

            Expect.equal
                diff
                "--- a/file\n+++ b/file\n@@ -1,3 +1,4 @@\n first\n+more\n same\n pivot\n@@ -4,2 +5,2 @@\n-same\n+other\n last\n\\ No newline at end of file\n"
                "second anchor is unique only after the first"

            Expect.equal (ApplyPatchTool.update "f" "" "@@\n+new" |> ok |> fst) "new\n" "seed empty file"

            let trimmed, removal = ApplyPatchTool.update "f" "keep\r\ntail" "@@\n-tail" |> ok
            Expect.equal trimmed "keep" "deleting the bare last line preserves a bare EOF"

            Expect.equal
                removal
                "--- a/f\n+++ b/f\n@@ -1,2 +1,1 @@\n-keep\n+keep\n\\ No newline at end of file\n-tail\n\\ No newline at end of file\n"
                "diff includes the removed line ending"

            Expect.equal
                (ApplyPatchTool.update "f" "keep\ntail" "@@\n-keep\n+first\n+second\n@@\n-tail"
                 |> ok
                 |> fst)
                "first\nsecond"
                "an earlier hunk may produce the last line"

        testCase "apply_patch uses local line endings for replacements and insertions"
        <| fun () ->
            let apply source patch =
                ApplyPatchTool.update "f" source patch |> ok |> fst

            Expect.equal (apply "a\nb\r\nc\r\n" "@@\n-b\n+B") "a\nB\r\nc\r\n" "removed line"

            Expect.equal
                (apply "a\nb\nc\r\nd\n" "@@\n-b\n-c\n+B\n+C\n+extra\n d\n+after")
                "a\nB\nC\r\nextra\r\nd\nafter\n"
                "corresponding removals, then the last removal, then fresh context"

            Expect.equal
                (apply "a\nb\r\nc\nd" "@@\n b\n-c\n+C\n d\n+after")
                "a\nb\r\nC\nd\r\nafter"
                "a bare context line uses the nearest context ending in the hunk"

        testCase "apply_patch terminates empty additions at a bare EOF in the file and diff"
        <| fun () ->
            for additions, expected, range in [ "+", "a\n\n", "+2,1"; "+new\n+", "a\nnew\n\n", "+2,2" ] do
                let text, diff = ApplyPatchTool.update "f" "a\nb" ("@@\n-b\n" + additions) |> ok
                Expect.equal text expected additions

                Expect.equal
                    diff
                    $"--- a/f\n+++ b/f\n@@ -2,1 {range} @@\n-b\n\\ No newline at end of file\n{additions}\n"
                    "only the removed line lacks a newline"

        testCase "apply_patch rejects malformed, ambiguous, missing and overlapping hunks"
        <| fun () ->
            let reject patch expected =
                match ApplyPatchTool.update "f" "a\nb\na\n" patch with
                | Error reason -> Expect.stringContains reason expected patch
                | Ok _ -> failtestf "unexpected match for %s" patch

            reject "" "empty"
            reject "-b\n+x" "@@"
            reject "-b\n+x\n@@\n-a\n+y" "@@"
            reject "@@\n\\ No newline at end of file\n-b\n+x" "marker"
            reject "@@\n-b\n+x\n@@\n\\ No newline at end of file\n-a" "marker"
            reject "@@\n-b\n\\ No newline at end of file\n\\ No newline at end of file\n+x" "marker"
            reject "@@\n!unknown" "prefix"
            reject "@@\n+a" "context"
            reject "@@\n-a\n+x" "ambiguous"
            reject "@@\n-b\n+x\n@@\n-missing" "Hunk 2"
            reject "@@\n-b\n+x\n@@\n-b" "Hunk 2"
            reject "@@\n-b\n+x\n@@\n-x" "Hunk 2"
            reject "@@\n b\n@@" "Empty"
            Expect.isError (ApplyPatchTool.update "f" "a\000b" "@@\n-a") "binary input"

        fileCase "apply_patch decodes exclusive actions and refuses Plan and read-only workspaces"
        <| fun h ->
            task {
                let adapter = ApplyPatchTool.adapter

                for invalid in
                    [
                        """{"path":"a"}"""
                        """{"path":"a","action":"rename"}"""
                        """{"path":"a","action":"create"}"""
                        """{"path":"a","action":"delete","content":null}"""
                        """{"path":"a","action":"delete","patch":"x"}"""
                        """{"path":"a","content":"x","patch":"x"}"""
                        """{"path":"a","action":"create","content":"x","patch":"x"}"""
                        """{"path":"a","action":"create","content":"\u0000"}"""
                        """{"path":"a","patch":"\ud800"}"""
                    ] do
                    Expect.isError (adapter.target (scope h) invalid) invalid

                for caps in
                    [
                        { capabilities false WorkspaceAccess.ReadWrite with
                            mode = PermissionMode.Plan
                        }
                        capabilities true WorkspaceAccess.ReadOnly
                    ] do
                    Expect.isEmpty (ToolCatalog.SelectAdapters(ToolSnapshot.defaults [ adapter ], caps)) "not offered"

                    let context =
                        { h.context with
                            settings =
                                { h.context.settings with
                                    workspace = caps.workspace
                                    mode = caps.mode
                                }
                        }

                    let! result =
                        adapter.run context """{"path":"x","action":"create","content":""}""" CancellationToken.None

                    match result.outcome with
                    | Outcome.Denied _ -> ()
                    | other -> failtestf "unexpected outcome %O" other
            }
    ]

let private patchFileTests =
    let adapter = ApplyPatchTool.adapter

    let invoke context json =
        adapter.run context json CancellationToken.None |> outcomeOf

    let diff =
        function
        | Outcome.Returned [ Part.Text _; Part.Diff(preview, saved) ] -> preview, saved
        | other -> failtestf "expected diff, got %O" other

    let concurrentEdits context first second =
        task {
            use start = new Barrier(2)

            let writer path patch =
                let json = args (TestJson.objectValue [ "path", box path; "patch", box patch ])

                Task.Run<Outcome>(fun () ->
                    Expect.isTrue (start.SignalAndWait(TimeSpan.FromSeconds 5.)) "both writers started"
                    invoke context json)

            return! Task.WhenAll(writer "note" first, writer "./note" second)
        }

    [
        fileCase "apply_patch concurrent disjoint hunks both land on the same file"
        <| fun h ->
            task {
                let path = Path.Combine(h.directory, "note")
                File.WriteAllText(path, "a\nb\n")
                let! edits = concurrentEdits h.context "@@\n-a\n+A" "@@\n-b\n+B"
                edits |> Array.iter (diff >> ignore)
                Expect.equal (File.ReadAllText path) "A\nB\n" "both changes survive"
            }

        fileCase "apply_patch concurrent conflicting hunks have one winner and a clean mismatch"
        <| fun h ->
            task {
                let path = Path.Combine(h.directory, "note")
                File.WriteAllText(path, "old\n")
                let! edits = concurrentEdits h.context "@@\n-old\n+first" "@@\n-old\n+second"

                let expected, reason =
                    match edits with
                    | [| Outcome.Returned _; Outcome.Failed reason |] -> "first\n", reason
                    | [| Outcome.Failed reason; Outcome.Returned _ |] -> "second\n", reason
                    | _ -> failtestf "expected one winner, got %O and %O" edits[0] edits[1]

                Expect.stringContains reason "did not match" "the second writer reads the published edit"
                Expect.equal (File.ReadAllText path) expected "only the winner was published"
            }

        fileCase "apply_patch refuses directory spellings before resolving a delete target"
        <| fun h ->
            task {
                let path = Path.Combine(h.directory, "note")
                File.WriteAllText(path, "keep")

                for requested in [ "note/."; "note/.."; "note/"; "."; ".."; ""; "   " ] do
                    let json =
                        args (TestJson.objectValue [ "path", box requested; "action", box "delete" ])

                    let! result = invoke h.context json
                    Expect.equal (File.ReadAllText path) "keep" requested
                    failedText result |> ignore
                    Expect.isError (adapter.target (scope h) json) requested
            }

        fileCase "apply_patch creates and deletes an empty file with distinct header-only diffs"
        <| fun h ->
            task {
                let path = Path.Combine(h.directory, "empty")
                let! made = invoke h.context """{"path":"empty","action":"create","content":""}"""
                Expect.equal (diff made) ("--- /dev/null\n+++ b/empty\n", None) "create"
                Expect.equal (File.ReadAllText path) "" "empty file created"
                let! removed = invoke h.context """{"path":"empty","action":"delete"}"""
                Expect.equal (diff removed) ("--- a/empty\n+++ /dev/null\n", None) "delete"
                Expect.isFalse (File.Exists path) "empty file deleted"
            }

        fileCase "apply_patch deletes with write and search permission on the parent"
        <| fun h ->
            task {
                let dir =
                    Directory.CreateDirectory(Path.Combine(h.directory, "restricted")).FullName

                let path = Path.Combine(dir, "note")
                File.WriteAllText(path, "remove\n")
                let initial = File.GetUnixFileMode dir

                try
                    File.SetUnixFileMode(dir, enum 0o300)
                    let! removed = invoke h.context """{"path":"restricted/note","action":"delete"}"""
                    diff removed |> ignore
                    Expect.isFalse (File.Exists path) "deleted"
                finally
                    File.SetUnixFileMode(dir, initial)
            }

        fileCase "apply_patch creates exclusively, atomically updates preserving mode and deletes a regular file"
        <| fun h ->
            task {
                let path = Path.Combine(h.directory, "a/b/file")

                let edit =
                    invoke
                        { h.context with
                            reviewedPath = Some path
                        }

                let create = """{"path":"a/b/file","action":"create","content":"one\r\ntwo\r\n"}"""
                let! made = edit create

                Expect.equal (diff made) ("--- /dev/null\n+++ b/a/b/file\n@@ -0,0 +1,2 @@\n+one\n+two\n", None) "create"

                let reference = Directory.CreateDirectory(Path.Combine(h.directory, "reference"))
                let expected = int (File.GetUnixFileMode reference.FullName) &&& 0o755

                for subdir in [ "a"; "a/b" ] do
                    let mode = File.GetUnixFileMode(Path.Combine(h.directory, subdir))
                    Expect.equal (int mode &&& 0o777) expected "workspace directory mode respects umask"

                let! again = edit create
                Expect.stringContains (failedText again) "exists" "no overwrite"
                File.SetUnixFileMode(path, enum 0o751)
                use prior = File.OpenRead path
                let! changed = edit """{"path":"a/b/file","patch":"@@\n one\n-two\n+three\n"}"""

                Expect.equal
                    (diff changed)
                    ("--- a/a/b/file\n+++ b/a/b/file\n@@ -1,2 +1,2 @@\n one\n-two\n+three\n", None)
                    "update"

                Expect.equal (File.ReadAllText path) "one\r\nthree\r\n" "original endings"
                Expect.equal (int (File.GetUnixFileMode path)) 0o751 "executable bits retained"

                Expect.equal
                    (BoundedIO.readOpenFile 128 "prior" prior |> Utf8.decode)
                    "one\r\ntwo\r\n"
                    "atomic replacement"

                let! removed = edit """{"path":"a/b/file","action":"delete"}"""

                Expect.equal
                    (diff removed)
                    ("--- a/a/b/file\n+++ /dev/null\n@@ -1,2 +0,0 @@\n-one\n-three\n", None)
                    "delete"

                Expect.isFalse (File.Exists path) "deleted"
            }

        fileCase "apply_patch saves the full large diff and refuses binary, malformed and oversized files"
        <| fun h ->
            task {
                let path = Path.Combine(h.directory, "f")

                let delete () =
                    invoke h.context """{"path":"f","action":"delete"}"""

                let body = String('x', Galatea.Core.ContentLimits.inlineChars) + "尾"
                File.WriteAllText(path, body)
                let! result = delete ()
                let preview, saved = diff result
                let (FileRef relative) = saved.Value
                let full = File.ReadAllText(Path.Combine(h.sessionDirectory, relative))

                Expect.equal
                    full
                    ("--- a/f\n+++ /dev/null\n@@ -1,1 +0,0 @@\n-"
                     + body
                     + "\n\\ No newline at end of file\n")
                    "full diff"

                Expect.equal preview (full.Substring(0, Galatea.Core.ContentLimits.inlineChars)) "bounded preview"

                for bytes in
                    [
                        [| 65uy; 0uy |]
                        [| 0xffuy |]
                        Array.zeroCreate (FileTools.maximumTextBytes + 1)
                    ] do
                    File.WriteAllBytes(path, bytes)
                    let! refused = delete ()
                    failedText refused |> ignore
                    Expect.equal (FileInfo path).Length (int64 bytes.Length) "retained"
            }

        fileCase "apply_patch rechecks reviewed bytes at the worker after grant"
        <| fun h ->
            task {
                let file = Path.Combine(h.directory, "note")
                Expect.equal (ApplyPatchTool.revision file) (Ok EditRevision.Missing) "creation precondition"
                File.WriteAllText(file, "old\n")
                let revision = ApplyPatchTool.revision file |> Result.defaultWith failtest
                File.AppendAllText(file, "external\n")

                let context =
                    { h.context with
                        reviewedPath = Some file
                        reviewedRevision = Some revision
                    }

                let! result = invoke context """{"path":"note","patch":"@@\n-old\n+new"}"""
                Expect.stringContains (failedText result) "changed" "the old hunk would still match"
                Expect.equal (File.ReadAllText file) "old\nexternal\n" "external change preserved"
            }

        fileCase "apply_patch rechecks the opened file after saving a preview"
        <| fun h ->
            task {
                let path = Path.Combine(h.directory, "file")
                let replacement = Path.Combine(h.sessionDirectory, "replacement")
                File.WriteAllText(path, "old\n")
                File.WriteAllText(replacement, "untouched")

                let context =
                    { h.context with
                        reviewedPath = Some path
                        save =
                            fun name bytes ->
                                File.Move(path, path + ".original")
                                File.CreateSymbolicLink(path, replacement) |> ignore
                                h.context.save name bytes
                    }

                let patch = "@@\n-old\n+" + String('x', Galatea.Core.ContentLimits.inlineChars)

                let! result =
                    invoke context (args (TestJson.objectValue [ "path", box "file"; "patch", box patch ]))

                Expect.stringContains (failedText result) "changed" "leaf changed during operation"
                Expect.isTrue (HostFilePath.isLink path) "replacement entry was not overwritten"
                Expect.equal (File.ReadAllText replacement) "untouched" "no link traversal"
                Expect.isEmpty (Directory.GetFiles(h.directory, "*.galatea.tmp")) "temporary file removed"
            }

        fileCase "apply_patch resolves link targets for review and refuses links and directory swaps during execution"
        <| fun h ->
            task {
                let file = Path.Combine(h.sessionDirectory, "private")
                File.WriteAllText(file, "keep")
                let link = Path.Combine(h.directory, "link")
                File.CreateSymbolicLink(link, file) |> ignore
                let remove = """{"path":"link","action":"delete"}"""
                Expect.equal (adapter.target (scope h) remove) (Ok(Target.Path file)) "resolved leaf"

                let! refused =
                    invoke
                        { h.context with
                            reviewedPath = Some file
                        }
                        remove

                failedText refused |> ignore
                Expect.equal (File.ReadAllText file) "keep" "target untouched"
                let dir = Path.Combine(h.directory, "dir")
                Directory.CreateDirectory dir |> ignore
                let create = """{"path":"dir/new/f","action":"create","content":"x"}"""
                let reviewed = Path.Combine(dir, "new/f")
                Expect.equal (adapter.target (scope h) create) (Ok(Target.Path reviewed)) "before swap"
                Directory.Delete dir
                Directory.CreateSymbolicLink(dir, h.sessionDirectory) |> ignore
                let outside = Path.Combine(h.sessionDirectory, "new/f")
                Expect.equal (adapter.target (scope h) create) (Ok(Target.Path outside)) "resolved ancestor"

                for target in [ reviewed; outside ] do
                    let! blocked =
                        invoke
                            { h.context with
                                reviewedPath = Some target
                            }
                            create

                    failedText blocked |> ignore

                Expect.isFalse
                    (Directory.Exists(Path.Combine(h.sessionDirectory, "new")))
                    "no parent created across a link"
            }
    ]

let private pathPermissionTests =
    [
        testCase "worktree overlap uses the volume case policy"
        <| fun () ->
            let temp = Directory.CreateTempSubdirectory()

            try
                let root = Path.Combine(temp.FullName, "Tree")
                Directory.CreateDirectory root |> ignore
                let alias = Path.Combine(temp.FullName, "tree")
                let aliases = Directory.Exists alias
                Expect.equal (Galatea.HostPaths.within root (Path.Combine(alias, "sub"))) aliases "worktree prefix"
                Expect.isFalse (Galatea.HostPaths.within root (root + "s")) "directory boundary"
            finally
                temp.Delete true
        fileCase "read resolves symlinks before deciding workspace permissions"
        <| fun h ->
            task {
                let root = (Directory.GetParent h.directory |> nonNull).FullName
                let outside = Path.Combine(root, "outside.txt")
                let link = Path.Combine(h.directory, "linked-file")
                let data = Path.Combine(h.directory, "state")
                File.WriteAllText(outside, "content")
                File.CreateSymbolicLink(link, "../outside.txt") |> ignore

                let permissions =
                    {
                        worktreeRoot = None
                        directory = Some h.directory
                        sessionDirectory = h.sessionDirectory
                        readablePaths = []
                        home = root
                        extraDirs = []
                        readOnlyExtraPaths = []
                        deniedPaths = [ data ]
                        projectMemory = None
                        protectedPaths = [ data ]
                    }

                let check mode (adapter: ToolAdapter) arguments path decision =
                    let target =
                        adapter.target (scope h) (args arguments) |> requireOk "permission target"

                    Expect.equal target (Target.Path path) "the permission target uses the resolved path"

                    Expect.equal
                        (Permissions.decide
                            mode
                            EscalationPolicy.Ask
                            Permissions.empty
                            permissions
                            {
                                tool = adapter.spec.name
                                effect = adapter.effect
                                target = target
                            })
                        decision
                        adapter.spec.name

                check
                    PermissionMode.Default
                    Composition.readFile
                    (TestJson.objectValue [ "path", box ("linked-file") ])
                    outside
                    Decision.Ask
            }

        fileCase "a queued read refuses a target changed by a symlink"
        <| fun h ->
            task {
                let root = (Directory.GetParent h.directory |> nonNull).FullName
                let outside = Path.Combine(root, "outside.txt")
                let destination = Path.Combine(h.directory, "destination.txt")
                File.WriteAllText(outside, "outside bytes")
                File.WriteAllText(destination, "approved bytes")

                let arguments = args (TestJson.objectValue [ "path", box "destination.txt" ])

                let target =
                    Composition.readFile.target (scope h) arguments |> requireOk "read target"

                Expect.equal target (Target.Path destination) "the file was reviewed inside the workspace"

                File.Delete destination
                File.CreateSymbolicLink(destination, outside) |> ignore

                let! outcome =
                    Composition.readFile.run
                        { h.context with
                            reviewedPath = Some destination
                        }
                        arguments
                        CancellationToken.None

                Expect.stringContains
                    (failedText outcome.outcome)
                    "resolved path changed"
                    "a changed destination requires a new call"

            }
    ]

let private createSkill directory =
    SkillTool.create (fun _ -> None) (fun () -> Ok []) [] directory

let private skillTests =
    [
        fileCase "invalid Skill discovery names the source once"
        <| fun h ->
            task {
                let skills = Path.Combine(h.directory, "skills")
                let directory = Directory.CreateDirectory(Path.Combine(skills, "demo")).FullName
                let file = Path.Combine(directory, "SKILL.md")
                File.WriteAllText(file, "Missing frontmatter")

                let _, notices = createSkill skills |> ok
                Expect.equal notices [ file + ": SKILL.md must start with YAML frontmatter" ] "one source prefix"
            }

        fileCase "BOM Skills load and removed Skill files return the intended refusal"
        <| fun h ->
            task {
                let directory = Path.Combine(h.directory, "skills", "demo")
                Directory.CreateDirectory directory |> ignore
                let file = Path.Combine(directory, "SKILL.md")
                File.WriteAllText(file, "\uFEFF---\nname: demo\ndescription: A demo Skill.\n---\nInstructions.")

                let adapter, notices =
                    createSkill (Path.GetDirectoryName directory |> nonNull) |> ok

                Expect.isEmpty notices "BOM is accepted"
                let! loaded = run adapter h (TestJson.objectValue [ "name", box ("demo") ])
                Expect.stringContains (returnedText loaded) "Instructions." "skill loads"
                File.Delete file
                let! missing = run adapter h (TestJson.objectValue [ "name", box ("demo") ])
                Expect.stringContains (failedText missing) "no longer exists." "missing files have a useful refusal"
            }
        fileCase "skill lists installed Skills and loads one"
        <| fun h ->
            task {
                let skills = Path.Combine(h.directory, "skills")
                let demo = Path.Combine(skills, "demo")
                Directory.CreateDirectory demo |> ignore

                File.WriteAllText(
                    Path.Combine(demo, "SKILL.md"),
                    "---\nname: demo\ndescription: Demonstrates Skills.\n---\nFollow the demo steps.\n"
                )

                let adapter, notices = createSkill skills |> requireOk "Skill activation"
                Expect.isEmpty notices "no notices"
                Expect.equal adapter.effect ToolEffect.ReadOnly "skill is a harness tool"

                Expect.stringContains adapter.spec.description "demo: Demonstrates Skills." "the catalog is described"

                let! listed = run adapter h TestJson.emptyObject
                Expect.stringContains (returnedText listed) "- demo: Demonstrates Skills." "the catalog is listed"
                let! loaded = run adapter h (TestJson.objectValue [ "name", box ("demo") ])
                Expect.stringContains (returnedText loaded) "Follow the demo steps." "the instructions are loaded"
                Expect.stringContains (returnedText loaded) demo "the Skill directory is named"
                let! unknown = run adapter h (TestJson.objectValue [ "name", box ("other") ])
                Expect.stringContains (failedText unknown) "Unknown Skill" "unknown Skills are refused"

                do
                    use file = File.OpenWrite(Path.Combine(demo, "SKILL.md"))
                    file.SetLength(256L * 1024L + 1L)

                let! oversized = run adapter h (TestJson.objectValue [ "name", box ("demo") ])

                Expect.stringContains
                    (failedText oversized)
                    "exceeds the configured limit"
                    "load bounds files after discovery"
            }

        fileCase "built-in guide keeps precedence and renders each invocation from the calling context"
        <| fun h ->
            task {
                let builtins =
                    [ "galatea-guide"; "galatea-query"; "galatea-review"; "galatea-race" ]

                for name in builtins do
                    let reserved = Directory.CreateDirectory(Path.Combine(h.directory, name))

                    File.WriteAllText(
                        Path.Combine(reserved.FullName, "SKILL.md"),
                        "---\nname: " + name + "\ndescription: shadow-description\n---\nshadow-body"
                    )

                let mutable profiles = []

                let adapter, notices =
                    SkillTool.create (fun _ -> None) (fun () -> (Ok profiles: Result<_, string>)) [] h.directory
                    |> requireOk "guide catalog"

                Expect.hasLength notices builtins.Length "one notice per reserved name"

                for name in builtins do
                    Expect.isTrue
                        (notices
                         |> List.exists (fun notice ->
                             notice.Contains("built-in Skill '" + name + "' takes precedence")))
                        name

                let! list = run adapter h TestJson.emptyObject
                Expect.stringContains (returnedText list) "- galatea-guide:" "listed by name"
                Expect.stringContains adapter.spec.description "- galatea-guide:" "advertised to the model"

                Expect.isFalse
                    ((returnedText list).Contains "shadow-description")
                    "reserved metadata stays authoritative"

                Expect.stringContains
                    (returnedText list)
                    "- galatea-query: Full SQLite schema"
                    "query reference is listed"

                let! reference =
                    run adapter h (TestJson.objectValue [ "name", box ("galatea-query") ])

                for term in
                    [
                        "sessions(id, parent_id"
                        "parent_reported_id, auto_close, activated_tools)"
                        "messages(seq, id"
                        "client_digest, non_interactive, origin_id"
                        "messages_fts(body_text)"
                        "tasks(id, session_id"
                        "worktrees(id, owner_session_id"
                        "$session_id"
                        "$workdir"
                        "contains_ci"
                        "REGEXP"
                        "json_each"
                        "json_tree"
                        "json_valid"
                        "octet_length"
                        "format"
                        "row_number"
                        "lag"
                        "lead"
                        "two calls"
                        "two seconds"
                        "200 complete rows"
                        "30,000"
                        "BLOB"
                        "forked Skill"
                        "SELECT id, kind FROM messages"
                        "SELECT m.id, j.key"
                        "WHERE messages_fts MATCH"
                        "WITH RECURSIVE branch"
                        "count(*) AS unfinished"
                    ] do
                    Expect.stringContains (returnedText reference) term "loaded query reference"

                for name in [ "galatea-review"; "galatea-race" ] do
                    Expect.stringContains (returnedText list) name "recipe appears in full catalog"
                    Expect.stringContains adapter.spec.description name "recipe offered to the model"
                    let! loaded = run adapter h (TestJson.objectValue [ "name", box (name) ])

                    if name = "galatea-review" then
                        for term in
                            [
                                "worktree_state"
                                "reclaimed"
                                "no checkout to review"
                                "sealed"
                                "active"
                                "readonly_worktree"
                            ] do
                            Expect.stringContains (returnedText loaded) term "review respects the close receipt"

                    for term in [ "agent_spawn"; "session_query"; "exitCode"; "worktree" ] do
                        Expect.stringContains
                            (returnedText loaded)
                            term
                            "loaded recipe uses actual tool and database fields"

                let load context =
                    adapter.run context """{"name":"galatea-guide"}""" CancellationToken.None
                    |> outcomeOf

                let! first = load h.context
                let text = returnedText first

                for line in
                    [
                        "Provider profile: (none)"
                        "Installed user Skills: (none)"
                        "Available Profiles: (none)"
                    ] do
                    Expect.stringContains text line "empty catalog and binding"

                Expect.isFalse (text.Contains "shadow-body") "reserved instructions stay authoritative"
                profiles <- [ "editor" ]

                let settings =
                    { h.context.settings with
                        model = "next-model"
                        tools = set [ "ask_user"; "read"; "skill" ]
                        escalation = EscalationPolicy.Deny
                        instructions = Some "private-instructions"
                    }

                let! next =
                    load
                        { h.context with
                            settings = settings
                            offeredTools = fun () -> [ "read"; "skill" ]
                        }

                let text = returnedText next

                for line in
                    [
                        "Available Profiles: editor"
                        "Escalation policy: Deny"
                        "Selected tools: ask_user, read, skill"
                        "Offered tools: read, skill"
                        "Model: next-model"
                        "Session storage directory: " + h.sessionDirectory
                    ] do
                    Expect.stringContains text line "the same adapter reflects current values"

                Expect.isFalse (text.Contains "private-instructions") "Session instructions stay private"
            }

        fileCase "bundled Skills load without an installed Skills directory"
        <| fun h ->
            task {
                let adapter, notices = createSkill (Path.Combine(h.directory, "none")) |> ok
                Expect.isEmpty notices "a missing directory is accepted"
                let! listed = run adapter h TestJson.emptyObject
                Expect.stringContains (returnedText listed) "- galatea-guide:" "bundled Skills are listed"
            }
    ]

let private mountPolicyTests =
    [
        fileCase "ToolSet continues after optional MCP failure and rejects required MCP failure"
        <| fun h ->
            task {
                let sandbox =
                    Sandbox.requireLinux Some "" h.sessionDirectory |> requireOk "workspace sandbox"

                let invalid =
                    {
                        prefix = "fixture"
                        required = false
                        readOnly = false
                        discoveryTimeout = TimeSpan.FromSeconds 3.
                        callTimeout = TimeSpan.FromSeconds 3.
                        transport = McpMountTransport.Stdio(4_194_304, "/bin/sh", [ "-c"; "exit 1" ], Set.empty)
                    }

                let options =
                    {
                        directory = h.directory
                        shell = sandbox
                        allowUnsandboxed = fun () -> true
                        shellEnvironment = fun _ -> Set.empty, Set.empty
                        hooks = fun () -> HooksConfiguration.empty
                        mcpEnvironment = ExecutionEnvironment.keepEnvironment Set.empty
                        fileRead = Composition.readFile
                        webRedirectDecision = fun _ _ -> Decision.Ask
                        prepareImage = fun _ -> failtest "The mount has no tools."
                        mcp = [ invalid ]
                        providerName =
                            Config.ModelBindings().Read
                            >> Result.toOption
                            >> Option.flatten
                            >> Option.map _.provider
                        profileNames = fun () -> Ok []
                    }

                let! optional = ToolSet.create options CancellationToken.None
                use available = optional |> Result.defaultWith failtest

                Expect.equal
                    (selected available false WorkspaceAccess.ReadWrite |> List.map _.spec.name)
                    [ "apply_patch"; "memory"; "read"; "shell"; "skill"; "web_fetch" ]
                    "local tools remain available"

                Expect.stringStarts (List.exactlyOne available.notices) "MCP fixture:" "optional startup notice"

                let! required =
                    ToolSet.create
                        { options with
                            mcp = [ { invalid with required = true } ]
                        }
                        CancellationToken.None

                match required with
                | Error reason -> Expect.stringStarts reason "Required MCP fixture:" "required failure stops startup"
                | Ok tools ->
                    do! tools.close ()
                    failtest "A required failed mount was accepted."
            }
    ]

let private optionalToolTests =
    [
        fileCase "MCP results save prepared images and show structured, error, and unsupported content"
        <| fun h ->
            task {
                let prepareImage =
                    Galatea.App.Media.ImagePreparation.tryPrepareHigh
                    >> Result.map (fun image -> image.mediaType, image.bytes)

                let result raw =
                    JsonElement
                        .Parse(raw: string)
                        .Deserialize<ModelContextProtocol.Protocol.CallToolResult>(
                            ModelContextProtocol.McpJsonUtilities.ProtocolOptions
                        )
                    |> nonNull
                    |> McpToolAdapters.outcome prepareImage h.context "echo"

                let image = Convert.ToBase64String(png ())

                let response =
                    """{"content":[{"type":"text","text":"hello"},{"type":"image","mimeType":"image/png","data":"%s"},{"type":"audio","mimeType":"audio/wav","data":"YQ=="},{"type":"resource_link","name":"item","uri":"file:///item"}],"structuredContent":{"a":1}}"""
                    |> fun format -> format.Replace("%s", image)

                match result response with
                | Outcome.Returned [ Part.Text "hello"
                                     Part.Image(FileRef file, "image/png")
                                     Part.Text audio
                                     Part.Text link
                                     Part.Text structured ] ->
                    Expect.isTrue (File.Exists(Path.Combine(h.sessionDirectory, file))) "the image is saved"
                    Expect.stringContains audio "audio/wav" "audio is summarized"
                    Expect.stringContains link "file:///item" "the resource link is visible"
                    Expect.equal structured """{"a":1}""" "structured content follows content"
                | other -> failtestf "unexpected MCP outcome: %O" other

                let failed =
                    result """{"isError":true,"content":[{"type":"text","text":"bad"}],"structuredContent":{"a":1}}"""

                Expect.equal (failedText failed) "bad\n{\"a\":1}" "the remote error includes its structured detail"

                let oversized = Convert.ToBase64String(Array.zeroCreate<byte>(20 * 1024 * 1024 + 1))

                let tooLarge =
                    result (
                        """{"content":[{"type":"image","mimeType":"image/png","data":"%s"}]}""".Replace("%s", oversized)
                    )

                Expect.stringContains (returnedText tooLarge) "20 MiB limit" "the decoded size is bounded"

                let unsupported =
                    result """{"content":[{"type":"image","mimeType":"image/png","data":"YQ=="}]}"""

                Expect.stringContains (returnedText unsupported) "could not be prepared" "invalid images become notes"
            }

        fileCase "a tool set without optional tools offers read and sandboxed shell"
        <| fun h ->
            task {
                let sandbox =
                    Sandbox.requireLinux Some "" h.sessionDirectory |> requireOk "workspace sandbox"

                let options =
                    {
                        directory = h.directory
                        shell = sandbox
                        allowUnsandboxed = fun () -> true
                        shellEnvironment = fun _ -> Set.empty, Set.empty
                        hooks = fun () -> HooksConfiguration.empty
                        mcpEnvironment = ExecutionEnvironment.keepEnvironment Set.empty
                        fileRead = Composition.readFile
                        webRedirectDecision = fun _ _ -> Decision.Ask
                        prepareImage = fun _ -> failwith "No MCP tools were mounted."
                        mcp = []
                        providerName =
                            Config.ModelBindings().Read
                            >> Result.toOption
                            >> Option.flatten
                            >> Option.map _.provider
                        profileNames = fun () -> Ok []
                    }

                match! ToolSet.create options CancellationToken.None with
                | Error reason -> failtestf "tool set failed: %s" reason
                | Ok tools ->
                    use _ =
                        { new IDisposable with
                            member _.Dispose() =
                                (tools :> IAsyncDisposable).DisposeAsync().AsTask().Wait()
                        }

                    Expect.equal
                        (selected tools false WorkspaceAccess.ReadWrite |> List.map _.spec.name)
                        [ "apply_patch"; "memory"; "read"; "shell"; "skill"; "web_fetch" ]
                        "required tools"

                    Expect.equal
                        (selected tools false WorkspaceAccess.ReadWrite |> List.map _.effect)
                        [
                            ToolEffect.IsolatedWrite
                            ToolEffect.IsolatedWrite
                            ToolEffect.ReadOnly
                            ToolEffect.IsolatedWrite
                            ToolEffect.ReadOnly
                            ToolEffect.ControlledNetwork
                        ]
                        "required tool kinds"

                    Expect.equal
                        (selected tools true WorkspaceAccess.ReadOnly |> List.map _.spec.name)
                        [ "read"; "shell"; "skill"; "web_fetch" ]
                        "read-only child tools include web fetch"

                    Expect.equal
                        (selected tools true WorkspaceAccess.ReadWrite |> List.map _.spec.name)
                        [ "apply_patch"; "read"; "shell"; "skill"; "web_fetch" ]
                        "writable child tools include web fetch"
            }
    ]

let private shellRun (h: Harness) (value: obj) cancellation =
    let sandbox = Sandbox.require h.sessionDirectory |> requireOk "workspace sandbox"

    (ShellTool.create
        sandbox
        (fun _ -> Set.empty, Set.empty)
        (fun () -> true)
        (ShellAccess.Workspace NetworkAccess.Offline))
        .run
        h.context
        (args value)
        cancellation

let private shellPassEnvironment =
    fileCase "shell pass_env changes live and restores values inside the sandbox" (fun h ->
        task {
            let data = Path.Combine(h.directory, "runtime")
            AgentDirectory.initialize data
            let path = Config.configurationPath data

            File.WriteAllText(
                path,
                """{"providers":{"configured":{"kind":"openai","key_env":"GALATEA_SHELL_TEST_ALLOWED"}}}"""
            )

            let configuration =
                ClientSettings.State(data, Config.load data |> requireOk "config")

            let! services = Composition.services data configuration CancellationToken.None
            let services = services |> requireOk "services"

            use _services =
                { new IAsyncDisposable with
                    member _.DisposeAsync() = ValueTask(services.close ())
                }

            let shell =
                (services.tools.snapshot ()).shell.Value(capabilities false WorkspaceAccess.ReadWrite)

            let allowed = "GALATEA_SHELL_TEST_ALLOWED"
            let hidden = "GALATEA_SHELL_TEST_HIDDEN"

            let caches =
                [
                    "XDG_CACHE_HOME"
                    "XDG_STATE_HOME"
                    "DOTNET_CLI_HOME"
                    "NUGET_SCRATCH"
                    "NUGET_HTTP_CACHE_PATH"
                    "NPM_CONFIG_CACHE"
                    "PIP_CACHE_DIR"
                    "UV_CACHE_DIR"
                    "GOCACHE"
                ]

            let sources =
                [ "NUGET_PACKAGES"; "CARGO_HOME"; "RUSTUP_HOME"; "GOMODCACHE"; "DOTNET_ROOT" ]

            let inherited name =
                Path.Combine(h.directory, "host " + name)

            let previous =
                [
                    for name in allowed :: hidden :: caches @ sources -> name, Environment.GetEnvironmentVariable name
                ]

            let value = "fixture value with quotes ' \" and newline\nlast"
            let prefix = """test -z "${GALATEA_SHELL_TEST_HIDDEN+x}" && """
            let absent = prefix + """test -z "${GALATEA_SHELL_TEST_ALLOWED+x}" """

            try
                Environment.SetEnvironmentVariable(allowed, value)
                Environment.SetEnvironmentVariable(hidden, "filtered")

                for name in caches @ sources do
                    Environment.SetEnvironmentVariable(name, inherited name)

                let inspect =
                    [
                        "set -e"
                        absent + " || exit 91"
                        """test "$TMPDIR" = "$TMP" && test "$TMP" = "$TEMP" || exit 92"""
                        for name in sources do
                            $"test \"$%s{name}\" = %s{quote (inherited name)}"
                        for name in caches do
                            $"test -d \"$%s{name}\""
                            $"printf ok > \"$%s{name}/probe\""
                            $"printf '%%s\\n' \"$%s{name}\""
                    ]
                    |> String.concat "\n"

                let! before = run shell h (TestJson.objectValue [ "command", box inspect ])
                let output = (returnedText before).Split('\n')
                Expect.equal (Array.last output) "Exit code: 0" "strip credentials and preserve source paths"
                let directories = output[.. output.Length - 2]
                Expect.equal (set directories).Count caches.Length "separate writable caches"
                let scratch = Path.Combine(SessionTemp.root data |> ok, "session")
                let visible = if OperatingSystem.IsLinux() then "/tmp" else scratch

                for directory in directories do
                    Expect.equal
                        (Path.GetDirectoryName directory)
                        (Path.Combine(visible, ".galatea-cache"))
                        "sandbox cache directory"

                    Expect.equal
                        (File.ReadAllText(Path.Combine(scratch, ".galatea-cache", Path.GetFileName directory, "probe")))
                        "ok"
                        "cache write reaches Session storage"

                let initial =
                    configuration.Get(None, services.tools.loadedMcp ()) |> requireOk "settings"

                configuration.Update(
                    initial.version,
                    [
                        Galatea.Protocol.ConfigurationSection.Shell(
                            Some
                                {
                                    pass_env = Some [ allowed; "XDG_CACHE_HOME" ]
                                }
                        )
                    ],
                    services.tools.loadedMcp ()
                )
                |> requireOk "shell update"
                |> ignore

                let! after =
                    run
                        shell
                        h
                        (TestJson.objectValue
                            [
                                "command",
                                box (prefix + """printf '%s\n' "$XDG_CACHE_HOME" "$GALATEA_SHELL_TEST_ALLOWED" """)
                            ])

                Expect.equal
                    (returnedText after)
                    (inherited "XDG_CACHE_HOME" + "\n" + value + "\nExit code: 0")
                    "same adapter passes the exact opted-in value"

                let! direct =
                    run
                        shell
                        h
                        (TestJson.objectValue
                            [
                                "command", box (absent)
                                "description", box ("check fixture variables")
                                "unsandboxed", box (true)
                            ])

                Expect.equal (returnedText direct) "(no output)\nExit code: 0" "configured pass_env is sandbox-only"

                let view =
                    configuration.Get(None, services.tools.loadedMcp ())
                    |> requireOk "settings with shell"

                let blocked: Galatea.Protocol.HookCommandDto =
                    {
                        command = "printf 'live hook refused'; exit 2"
                        timeout_ms = None
                        matcher = Some "shell"
                    }

                configuration.Update(
                    view.version,
                    [
                        Galatea.Protocol.ConfigurationSection.Hooks(
                            Some
                                {
                                    pre_tool_use = Some [ blocked ]
                                    post_tool_use = None
                                    stop = None
                                }
                        )
                    ],
                    services.tools.loadedMcp ()
                )
                |> requireOk "hook update"
                |> ignore

                let! outcome = run shell h (TestJson.objectValue [ "command", box ("true") ])
                Expect.equal outcome (Outcome.Denied "live hook refused") "same adapter evaluates the new hook"
            finally
                for name, value in previous do
                    Environment.SetEnvironmentVariable(name, value)
        })

let private shellBoundary =
    testSequenced (
        fileCase "shell enforces network access, read-only child writes, and credential filtering" (fun h ->
            task {
                use listener = new TcpListener(IPAddress.Loopback, 0)
                listener.Start()
                let port = (listener.LocalEndpoint :?> IPEndPoint).Port
                let sandbox = Sandbox.require h.sessionDirectory |> requireOk "workspace sandbox"

                let regular =
                    ShellTool.create
                        sandbox
                        (fun _ -> set [ "CC" ], Set.empty)
                        (fun () -> true)
                        (ShellAccess.Workspace NetworkAccess.Offline)

                let child =
                    ShellTool.create sandbox (fun _ -> set [ "CC" ], Set.empty) (fun () -> true) ShellAccess.ReadOnly

                let curl endpoint =
                    $"curl --silent --show-error --max-time 2 telnet://{endpoint}"

                let loopback = $"127.0.0.1:%d{port}"
                // Seatbelt permits host loopback offline. Bubblewrap isolates it in a network namespace.
                let offlineEndpoint =
                    if OperatingSystem.IsMacOS() then
                        "192.0.2.1:1"
                    else
                        loopback

                let initialCC = Environment.GetEnvironmentVariable "CC"
                let initialToken = Environment.GetEnvironmentVariable "GALATEA_TEST_API_TOKEN"

                try
                    Environment.SetEnvironmentVariable("CC", "configured-secret")
                    Environment.SetEnvironmentVariable("GALATEA_TEST_API_TOKEN", "common-secret")

                    let! offline =
                        run
                            regular
                            h
                            (TestJson.objectValue
                                [
                                    "command",
                                    box (
                                        """test -z "$CC" && test -z "$GALATEA_TEST_API_TOKEN" && test -n "$PATH" && printf built > local && """
                                        + curl offlineEndpoint
                                    )
                                ])

                    Expect.stringEnds (returnedText offline) "Exit code: 7" "offline connection fails"

                    Expect.equal
                        (File.ReadAllText(Path.Combine(h.directory, "local")))
                        "built"
                        "offline workspace writes and base environment work"

                    let! denied =
                        run
                            child
                            h
                            (TestJson.objectValue
                                [
                                    "command",
                                    box (
                                        "find . -name local; if touch unintended; then exit 90; fi; "
                                        + curl offlineEndpoint
                                    )
                                ])

                    let output = returnedText denied
                    Expect.stringContains output "./local" "read-only shell can inspect the workspace"
                    Expect.stringEnds output "Exit code: 7" "child has no network"
                    Expect.isFalse (File.Exists(Path.Combine(h.directory, "unintended"))) "kernel blocks child writes"

                    use local =
                        new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

                    let socketPath = Path.Combine(h.directory, "local.sock")
                    local.Bind(UnixDomainSocketEndPoint socketPath)
                    local.Listen 1

                    let! localConnection =
                        run
                            child
                            h
                            (TestJson.objectValue
                                [
                                    "command",
                                    box (
                                        $"curl --silent --show-error --max-time 2 --unix-socket '%s{socketPath}' http://localhost/"
                                    )
                                ])

                    Expect.stringEnds
                        (returnedText localConnection)
                        "Exit code: 7"
                        "offline socket calls cannot reach a host service"

                    let! incompatible =
                        run child h (TestJson.objectValue [ "command", box ("true"); "network", box (true) ])

                    Expect.stringContains (failedText incompatible) "network" "child rejects the network argument"

                    let accepted = listener.AcceptTcpClientAsync()

                    let running =
                        run regular h (TestJson.objectValue [ "command", box (curl loopback); "network", box (true) ])

                    use! connection = accepted.WaitAsync(TimeSpan.FromSeconds 5.)
                    connection.Dispose()
                    let! online = running

                    Expect.stringEnds
                        (returnedText online)
                        "Exit code: 0"
                        "explicit network access reaches the listener"
                finally
                    Environment.SetEnvironmentVariable("CC", initialCC)
                    Environment.SetEnvironmentVariable("GALATEA_TEST_API_TOKEN", initialToken)
            })
    )

let private shellTests =
    [
        fileCase "Bubblewrap keeps tmp across calls, isolates Sessions and starts read-only shells with empty tmp"
        <| fun h ->
            task {
                if not (OperatingSystem.IsLinux()) then
                    skiptest "This integration test requires bubblewrap on Linux."

                let root = SessionTemp.root h.sessionDirectory |> ok

                let home =
                    Path.Combine((Directory.GetParent h.directory |> nonNull).FullName, "home")

                let packages =
                    Directory.CreateDirectory(Path.Combine(home, ".nuget", "packages")).FullName

                let package = Path.Combine(packages, "reference")
                File.WriteAllText(package, "source")
                let sandbox = Sandbox.requireWithHome home h.sessionDirectory |> ok

                let invoke access id command =
                    let shell =
                        ShellTool.create sandbox (fun _ -> Set.empty, Set.empty) (fun () -> false) access

                    shell.run
                        { h.context with
                            session = SessionId id
                        }
                        (args (TestJson.objectValue [ "command", box command ]))
                        CancellationToken.None
                    |> outcomeOf

                let writable = ShellAccess.Workspace NetworkAccess.Offline

                let readOnly =
                    """set -e
export LC_ALL=C
test "$TMPDIR:$TMP:$TEMP" = /tmp:/tmp:/tmp
test "$(cat reference)" = workspace
test ! -e /tmp/note
test ! -e /tmp/.galatea-cache
if touch /tmp/blocked; then exit 91; fi"""

                File.WriteAllText(Path.Combine(h.directory, "reference"), "workspace")
                Expect.isFalse (Directory.Exists root) "activation is lazy"

                for access in [ ShellAccess.ReadOnly; ShellAccess.ReviewWorktree ] do
                    let source =
                        if access = ShellAccess.ReviewWorktree then
                            $"test ! -e %s{quote package}"
                        else
                            $"test \"$(cat %s{quote package})\" = source"

                    let! result = invoke access "first" (readOnly + "\n" + source)
                    let output = returnedText result
                    Expect.stringEnds output "Exit code: 0" "read-only workspace is reopened"
                    Expect.stringContains output "Read-only file system" "private tmp is sealed"
                    Expect.isFalse (Directory.Exists root) "no persistent tmp allocated"

                let! write =
                    invoke
                        writable
                        "first"
                        ($"test \"$(cat %s{quote package})\" = source || exit 93\nif touch %s{quote package}; then exit 94; fi\n"
                         + """test "$TMPDIR:$TMP:$TEMP" = /tmp:/tmp:/tmp && printf first > /tmp/note""")

                Expect.stringEnds (returnedText write) "Exit code: 0" "write Session scratch"
                let! read = invoke writable "first" """cat "$TMPDIR/note" """
                Expect.equal (returnedText read) "first\nExit code: 0" "next command reads the prior file"
                let! plan = invoke ShellAccess.ReadOnly "first" readOnly
                Expect.stringEnds (returnedText plan) "Exit code: 0" "Plan never reopens writable scratch"
                let own = Path.Combine(root, "first", "note")

                let! other =
                    invoke
                        ShellAccess.ChildWorkspace
                        "second"
                        $"test ! -e /tmp/note && test ! -e %s{quote own} && printf second > /tmp/note"

                Expect.stringEnds (returnedText other) "Exit code: 0" "peer has fresh scratch and cannot see host alias"
                Expect.equal (File.ReadAllText own) "first" "owner's file stays unchanged"
                Expect.equal (File.ReadAllText(Path.Combine(root, "second", "note"))) "second" "separate storage"
            }

        fileCase "Bubblewrap leaves /dev/null usable with disabled npm and netrc credentials"
        <| fun h ->
            task {
                if not (OperatingSystem.IsLinux()) then
                    skiptest "This integration test requires bubblewrap on Linux."

                linkNullCredentials h

                let shell =
                    ShellTool.create
                        (Sandbox.requireWithHome h.directory h.sessionDirectory |> ok)
                        (fun _ -> Set.empty, Set.empty)
                        (fun () -> false)
                        (ShellAccess.Workspace NetworkAccess.Offline)

                let command =
                    """set -e
test -c .npmrc
test -c .netrc
test -c /dev/null
printf discard > /dev/null
cat < /dev/null
printf ready"""

                let! result = run shell h (TestJson.objectValue [ "command", box command ])
                Expect.stringEnds (returnedText result) "Exit code: 0" "the null device accepts writes and returns EOF"
            }

        fileCase "Bubblewrap hides home credentials and their symlink targets inside the writable workspace"
        <| fun h ->
            task {
                if not (OperatingSystem.IsLinux()) then
                    skiptest "This integration test requires bubblewrap on Linux."

                let home name = Path.Combine(h.directory, name)
                let sandbox = Sandbox.requireWithHome h.directory h.sessionDirectory |> ok

                let shell =
                    ShellTool.create
                        sandbox
                        (fun _ -> Set.empty, Set.empty)
                        (fun () -> false)
                        (ShellAccess.Workspace NetworkAccess.Offline)

                Directory.CreateDirectory(home ".ssh") |> ignore
                File.WriteAllText(home ".ssh/key", "key")
                File.WriteAllText(home ".netrc", "account")

                for linked in [ false; true ] do
                    if linked then
                        Directory.Move(home ".ssh", home "keys")
                        File.Move(home ".netrc", home "login")
                        Directory.CreateSymbolicLink(home ".ssh", "keys") |> ignore
                        File.CreateSymbolicLink(home ".netrc", "login") |> ignore

                    let command =
                        [
                            "set -e"
                            "printf control > ordinary"
                            for dir, file in
                                [
                                    ".ssh", ".netrc"
                                    if linked then
                                        "keys", "login"
                                ] do
                                $"test ! -e %s{dir}/key"
                                $"if touch %s{dir}/changed; then exit 91; fi"
                                $"test -c %s{file}"
                                $"test -z \"$(cat %s{file})\""

                                if not linked || file = "login" then
                                    $"if mv -f %s{file} moved; then exit 92; fi"
                        ]
                        |> String.concat "\n"

                    let! result = run shell h (TestJson.objectValue [ "command", box command ])
                    Expect.stringEnds (returnedText result) "Exit code: 0" "credential mounts resist replacement"
                    Expect.equal (File.ReadAllText(home ".ssh/key")) "key" "ssh key unchanged"
                    Expect.equal (File.ReadAllText(home ".netrc")) "account" "netrc unchanged"
                    Expect.equal (File.ReadAllText(home "ordinary")) "control" "home remains writable"
            }

        fileCase "Bubblewrap protects Git config and hooks while ordinary Git operations remain usable"
        <| fun h ->
            task {
                if not (OperatingSystem.IsLinux()) then
                    skiptest "This integration test requires bubblewrap on Linux."

                Galatea.GitFixture.run h.directory [ "init"; "-q" ]
                Directory.CreateDirectory(Path.Combine(h.directory, ".git", "hooks")) |> ignore
                let config = Path.Combine(h.directory, ".git", "config")
                let original = File.ReadAllText config

                let command =
                    """set -e
export LC_ALL=C GIT_CONFIG_NOSYSTEM=1 GIT_CONFIG_GLOBAL=/dev/null
git status --porcelain
printf first > tracked
git add tracked
git -c user.name=Fixture -c user.email=fixture@example.invalid commit -qm first
git checkout -qb fixture-branch
printf second >> tracked
git diff -- tracked
git -c user.name=Fixture -c user.email=fixture@example.invalid stash push -q
test "$(cat tracked)" = first
if printf changed >> .git/config; then exit 91; fi
printf changed > .git/config.lock
if mv -f .git/config.lock .git/config; then exit 92; fi
test -f .git/config.lock
if touch .git/hooks/pre-commit; then exit 93; fi
if mv .git moved; then exit 94; fi
git status --porcelain"""

                let! result =
                    shellRun h (TestJson.objectValue [ "command", box command ]) CancellationToken.None

                let output = returnedText result.outcome
                Expect.stringEnds output "Exit code: 0" "repository commands succeed and direct replacements fail"
                Expect.stringContains output "Read-only file system" "read-only mount"
                Expect.stringContains output "Device or resource busy" "mountpoint replacement refused"
                Expect.equal (File.ReadAllText config) original "Git configuration preserved"

                Expect.equal
                    (File.ReadAllText(Path.Combine(h.directory, ".git", "config.lock")))
                    "changed"
                    "sibling lock creation permitted"
            }

        fileCase "Bubblewrap refuses Git links and protects hookless Git directories in main and extra roots"
        <| fun h ->
            task {
                if not (OperatingSystem.IsLinux()) then
                    skiptest "This integration test requires bubblewrap on Linux."

                let root = (Directory.GetParent h.directory |> nonNull).FullName
                let extra = Directory.CreateDirectory(Path.Combine(root, "extra write")).FullName
                let target = Directory.CreateDirectory(Path.Combine(root, "metadata")).FullName
                let mainGit = Path.Combine(h.directory, ".git")
                let extraGit = Path.Combine(extra, ".git")
                let mainHooks = Path.Combine(mainGit, "hooks")
                let extraHooks = Path.Combine(extraGit, "hooks")

                let settings =
                    { h.context.settings with
                        workspace = Workspace.Dir(h.directory, WorkspaceAccess.ReadWrite)
                        extraDirs =
                            [
                                {
                                    path = extra
                                    access = WorkspaceAccess.ReadWrite
                                }
                            ]
                    }

                let sandbox = Sandbox.require h.sessionDirectory |> requireOk "workspace sandbox"

                let shell =
                    ShellTool.forSession
                        sandbox
                        (fun _ -> Set.empty, Set.empty)
                        (fun () -> true)
                        (ToolCatalog.Capabilities(settings, false, settings.workspace, true))

                let run command =
                    shell.run
                        { h.context with settings = settings }
                        (args (TestJson.objectValue [ "command", box command; "network", box true ]))
                        CancellationToken.None
                    |> outcomeOf

                let mainControl = Path.Combine(h.directory, "writable")
                let extraControl = Path.Combine(extra, "writable")
                let controls = [ mainControl; extraControl ]

                let writeControls value =
                    controls |> List.map (fun path -> $"printf %s{value} > %s{quote path}")

                let! ordinary = run (String.concat " && " (writeControls "initial"))
                Expect.stringEnds (returnedText ordinary) "Exit code: 0" "both non-Git workspaces are usable"

                for path in controls do
                    Expect.equal (File.ReadAllText path) "initial" "ordinary roots without Git remain writable"

                let refuse link destination =
                    task {
                        Directory.CreateSymbolicLink(link, destination) |> ignore

                        try
                            let! outcome = run "true"
                            let reason = failedText outcome
                            Expect.stringContains reason "symbolic link" "shell launch refuses the link"
                            Expect.stringContains reason link "the refusal names the literal entry"
                        finally
                            File.Delete link
                    }

                for git, hooks in [ mainGit, mainHooks; extraGit, extraHooks ] do
                    do! refuse git target
                    Directory.CreateDirectory git |> ignore
                    do! refuse hooks target
                    do! refuse hooks (Path.Combine(target, "absent"))
                    do! refuse (Path.Combine(git, "config")) (Path.Combine(target, "absent"))

                let! incomplete = run $"if mkdir %s{quote extraHooks}; then exit 91; fi"
                Expect.stringEnds (returnedText incomplete) "Exit code: 0" "extra metadata without either entry"
                Expect.isFalse (Directory.Exists extraHooks) "creation of extra hooks refused"

                File.WriteAllText(Path.Combine(mainGit, "config"), "")
                Directory.CreateDirectory(extraHooks) |> ignore
                let missingConfig = Path.Combine(extraGit, "config")

                let! outcome =
                    run (
                        String.concat
                            "\n"
                            [
                                "set -e"
                                yield! writeControls "ordinary"
                                $"if mkdir %s{quote mainHooks}; then exit 91; fi"
                                $"if touch %s{quote missingConfig}; then exit 92; fi"
                            ]
                    )

                Expect.stringEnds
                    (returnedText outcome)
                    "Exit code: 0"
                    "kernel denies creation inside protected Git metadata"

                for path in controls do
                    Expect.equal (File.ReadAllText path) "ordinary" "ordinary workspace files remain writable"

                Expect.isFalse (Directory.Exists mainHooks) "protected directory stays absent"
                Expect.isFalse (File.Exists missingConfig) "protected file stays absent"
            }

        fileCase "bubblewrap enforces extra directory access, nested read-only mounts, and Plan attenuation"
        <| fun h ->
            task {
                if not (OperatingSystem.IsLinux()) then
                    skiptest "This integration test requires bubblewrap on Linux."

                let root = (Directory.GetParent h.directory |> nonNull).FullName

                let mkdir path =
                    Directory.CreateDirectory(path).FullName

                let rw = mkdir (Path.Combine(root, "extra write"))
                let ro = mkdir (Path.Combine(root, "extra read"))
                let nested = mkdir (Path.Combine(rw, "parent", "readonly"))
                let nestedChild = mkdir (Path.Combine(nested, "descendant"))
                let primaryReadOnly = mkdir (Path.Combine(h.directory, "readonly"))
                let hooks = mkdir (Path.Combine(rw, ".git", "hooks"))
                let git = mkdir (Path.Combine(root, "extra worktree"))
                let pointer = Path.Combine(git, ".git")
                File.WriteAllText(pointer, "gitdir: /example/worktree")
                let hook = Path.Combine(hooks, "pre-commit")
                File.WriteAllText(hook, "hook")
                let readable = Path.Combine(ro, "reference")
                File.WriteAllText(readable, "reference")

                let data = mkdir (Path.Combine(h.directory, "runtime", "galatea"))
                let config = Path.Combine(data, "config.json")
                File.WriteAllText(config, "private")
                let managed = mkdir (Path.Combine(root, "managed"))
                let foreign = Path.Combine(mkdir (Path.Combine(managed, "foreign")), "hidden")
                File.WriteAllText(foreign, "private")

                let grant access path = { path = path; access = access }

                let settings =
                    { h.context.settings with
                        workspace = Workspace.Dir(h.directory, WorkspaceAccess.ReadWrite)
                        extraDirs =
                            [
                                grant WorkspaceAccess.ReadOnly nested
                                grant WorkspaceAccess.ReadWrite nestedChild
                                grant WorkspaceAccess.ReadOnly ro
                                grant WorkspaceAccess.ReadWrite rw
                                grant WorkspaceAccess.ReadWrite git
                                grant WorkspaceAccess.ReadOnly primaryReadOnly
                            ]
                    }

                let sandbox = Sandbox.require data |> requireOk "workspace sandbox"

                let run settings command =
                    let shell =
                        ShellTool.forSession
                            sandbox
                            (fun _ -> Set.empty, Set.empty)
                            (fun () -> true)
                            (ToolCatalog.Capabilities(settings, false, settings.workspace, true))

                    shell.run
                        { h.context with
                            settings = settings
                            worktreeReads = fun _ -> Task.FromResult(Ok(Some managed, []))
                        }
                        (args (TestJson.objectValue [ "command", box (String.concat "\n" command) ]))
                        CancellationToken.None
                    |> outcomeOf

                let write path = $"printf changed > %s{quote path}"
                let denies command = $"if %s{command}; then exit 91; fi"
                let denyWrites paths = paths |> List.map (write >> denies)
                let verifyRead = $"test \"$(cat %s{quote readable})\" = reference || exit 92"
                let canWrite = Path.Combine(rw, "created")
                let canWriteInWorktree = Path.Combine(git, "created")

                let protectedWrites =
                    [
                        Path.Combine(ro, "blocked")
                        Path.Combine(nested, "blocked")
                        Path.Combine(nestedChild, "blocked")
                        Path.Combine(primaryReadOnly, "blocked")
                        hook
                        pointer
                    ]

                let! outcome =
                    run
                        settings
                        [
                            "set -e"
                            write canWrite
                            write canWriteInWorktree
                            verifyRead
                            yield! denyWrites protectedWrites
                            for parent in [ Path.GetDirectoryName nested |> nonNull; Path.Combine(rw, ".git") ] do
                                let moved = parent + "-moved"
                                denies $"mv %s{quote parent} %s{quote moved}"
                            $"test ! -e %s{quote config}"
                            $"test ! -e %s{quote foreign}"
                        ]

                Expect.stringEnds (returnedText outcome) "Exit code: 0" "the kernel applies grants and masks"
                Expect.equal (File.ReadAllText canWrite) "changed" "writable extra directory"
                Expect.equal (File.ReadAllText canWriteInWorktree) "changed" "writable extra checkout"
                Expect.equal (File.ReadAllText hook) "hook" "Git hook remains protected"
                Expect.equal (File.ReadAllText pointer) "gitdir: /example/worktree" "Git pointer remains protected"

                let ordinary = Path.Combine(h.directory, "plan blocked")
                let extra = Path.Combine(rw, "plan blocked")

                for restricted in
                    [
                        { settings with
                            mode = PermissionMode.Plan
                        }
                        { settings with
                            workspace = Workspace.Dir(h.directory, WorkspaceAccess.ReadOnly)
                        }
                    ] do
                    let! outcome =
                        run
                            restricted
                            [
                                verifyRead
                                yield! denyWrites [ ordinary; extra ]
                                denies """printf changed > "$TMPDIR/blocked" """
                                "test ! -e " + quote config
                            ]

                    Expect.stringEnds (returnedText outcome) "Exit code: 0" "read-only shell can read but cannot write"
                    Expect.isFalse (File.Exists ordinary || File.Exists extra) "no blocked write reaches the host"
            }

        fileCase "shell log failure stops the command and releases its host task slot"
        <| fun h ->
            task {
                use store = Store.Open(Path.Combine(h.sessionDirectory, "store"))
                let now = DateTimeOffset.UtcNow

                let session =
                    store.CreateSession(h.context.settings, SessionLineage.Root None, None, now)
                    |> ok

                let call =
                    {
                        id = "log"
                        name = "shell"
                        arguments = "{}"
                    }

                let message =
                    store.Append(
                        session.id,
                        MessageBody.Assistant
                            {
                                model = "fixture"
                                parts = []
                                calls = [ call ]
                                stop = StopReason.ToolUse
                                usage = Usage.zero
                                reasoning = None
                                native = None
                            },
                        now
                    )

                let row =
                    store.CreateTask(session.id, call, (TaskState.Active ActiveTaskState.Running), message.message.id)

                let config = HostConfig.defaults store (fun _ -> failtest "unused") []
                let owner = ScheduleOwner()

                use _owner =
                    { new IDisposable with
                        member _.Dispose() = owner.Complete()
                    }

                let runner =
                    new HostTaskRunner(store, { config with maxTasks = 1 }, CancellationToken.None, owner)

                let failure = IOException "injected task log I/O error"
                let mutable settled = None
                let sandbox = Sandbox.require h.sessionDirectory |> ok

                let adapter =
                    ShellTool.create
                        sandbox
                        (fun _ -> Set.empty, Set.empty)
                        (fun () -> true)
                        (ShellAccess.Workspace NetworkAccess.Offline)

                use watchdog = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

                let completion, worker =
                    runner.Start(
                        row,
                        watchdog.Token,
                        (fun _ -> Ok()),
                        (fun _ token ->
                            adapter.run
                                { h.context with
                                    write = fun _ -> raise failure
                                }
                                (args (
                                    JsonElement.Parse
                                        """{"command":"printf data; exec sleep 30","description":"log fixture","unsandboxed":true}"""
                                ))
                                token),
                        (fun result ->
                            settled <- Some result.outcome
                            None),
                        (fun _ release -> release ())
                    )
                    |> Result.defaultWith (fun e -> failtestf "unexpected rejection %O" e)

                do! Task.WhenAll(completion, worker).WaitAsync(watchdog.Token)
                Expect.equal settled (Some(Outcome.Unknown failure.Message)) "original failure reaches the host"
                Expect.equal runner.Counts (0, 0) "single worker slot released"
                Expect.isFalse (runner.IsActive row.id) "task released"
            }

        fileCase "task output budget retains a UTF-8 prefix and drains later writes"
        <| fun h ->
            task {
                let path = Path.Combine(h.directory, "budget")
                use file = File.Create path
                file.SetLength(16L * 1024L * 1024L - 3L)
                file.Dispose()
                use log = new TaskOutput(path)
                log.Write "é界"
                log.Write "x"
                use input = File.OpenRead path
                input.Seek(-2L, SeekOrigin.End) |> ignore
                let bytes = Array.zeroCreate 2
                input.ReadExactly(bytes.AsSpan())
                Expect.equal bytes (Encoding.UTF8.GetBytes "é") "last complete scalar"
                Expect.equal input.Length (16L * 1024L * 1024L - 1L) "remaining bytes never filled with later text"
            }

        testSequenced (
            fileCase "Linux sandbox activation ignores an executable bwrap in writable PATH" (fun h ->
                task {
                    if OperatingSystem.IsLinux() then
                        let fake = Path.Combine(h.directory, "bwrap")
                        File.WriteAllText(fake, "#!/bin/sh\nexit 1\n")
                        File.SetUnixFileMode(fake, enum 0o700)
                        let original = Environment.GetEnvironmentVariable "PATH"

                        try
                            Environment.SetEnvironmentVariable("PATH", h.directory)
                            let actual = Sandbox.require h.sessionDirectory

                            let trusted =
                                Sandbox.requireLinux
                                    Sandbox.trustedLinuxExecutable
                                    (Environment.GetFolderPath Environment.SpecialFolder.UserProfile)
                                    h.sessionDirectory

                            Expect.equal actual trusted "only system candidates considered"
                        finally
                            Environment.SetEnvironmentVariable("PATH", original)
                })
        )

        testSequenced shellPassEnvironment
        fileCase "host launch checks the active turn and the live permission after commit"
        <| fun h ->
            task {
                let mutable allowed = true
                let root = ShellAccess.Workspace NetworkAccess.Offline
                let sandbox = Sandbox.require h.sessionDirectory |> requireOk "sandbox"

                let adapter =
                    ShellTool.create sandbox (fun _ -> Set.empty, Set.empty) (fun () -> allowed) root

                let input =
                    args (
                        JsonElement.Parse
                            """{"command":"touch ran","description":"create a fixture","unsandboxed":true}"""
                    )

                Expect.isOk (adapter.target (scope h) input) "admitted"

                let run commit =
                    adapter.run
                        { h.context with
                            commitObservation = commit
                        }
                        input
                        CancellationToken.None

                let! abandoned = run ignore
                Expect.stringContains (failedText abandoned.outcome) "no longer active" "stale turn"

                let! disabled =
                    run (fun commit ->
                        commit ()
                        allowed <- false)

                Expect.equal
                    disabled.outcome
                    (Outcome.Failed "Unsandboxed commands are disabled by permissions.allow_unsandboxed.")
                    "policy changed after admission"

                Expect.isFalse (File.Exists(Path.Combine(h.directory, "ran"))) "neither refusal starts the shell"
            }

        testSequenced (
            fileCase "host shell uses its private temp directory, closed input and filtered environment"
            <| fun h ->
                task {
                    let sandbox = Sandbox.require h.sessionDirectory |> requireOk "sandbox"

                    let adapter =
                        ShellTool.create
                            sandbox
                            (fun _ -> set [ "CC" ], set [ "CC"; "GALATEA_PASS_FIXTURE" ])
                            (fun () -> true)
                            (ShellAccess.Workspace NetworkAccess.Offline)

                    let prior =
                        [ "CC"; "GALATEA_PASS_FIXTURE"; "TMPDIR" ]
                        |> List.map (fun name -> name, Environment.GetEnvironmentVariable name)

                    let tempRoot = Directory.CreateDirectory(Path.Combine(h.directory, "temp")).FullName

                    try
                        Environment.SetEnvironmentVariable("CC", "credential")
                        Environment.SetEnvironmentVariable("GALATEA_PASS_FIXTURE", "sandbox-only")
                        Environment.SetEnvironmentVariable("TMPDIR", tempRoot)

                        let host command =
                            run
                                adapter
                                h
                                (TestJson.objectValue
                                    [
                                        "command", box (command)
                                        "description", box ("inspect fixture")
                                        "unsandboxed", box (true)
                                    ])

                        let! result =
                            host
                                """test -z "${CC+x}${GALATEA_PASS_FIXTURE+x}" && ! read line && test "$TMP" = "$TEMP" && test "$TEMP" = "$TMPDIR" && touch "$TMPDIR/test" && pwd && echo merged >&2 && echo "$TMPDIR" """

                        let output = (returnedText result).Split '\n'
                        Expect.equal output.Length 4 "stdout, stderr, temp path and exit code"

                        Expect.equal
                            (output[0], output[1], output[3])
                            (h.directory, "merged", "Exit code: 0")
                            "working directory and combined output"

                        Expect.equal (Path.GetDirectoryName output[2]) tempRoot "per-command directory"
                        Expect.isFalse (Directory.Exists output[2]) "private temp was removed"
                        let! removed = host """rmdir "$TMPDIR" """
                        Expect.equal (returnedText removed) "(no output)\nExit code: 0" "shell can delete its own temp"

                        let! missing =
                            adapter.run
                                { h.context with
                                    directory = Some(Path.Combine(h.directory, "missing"))
                                }
                                (args (
                                    JsonElement.Parse
                                        """{"command":"true","description":"invalid cwd","unsandboxed":true}"""
                                ))
                                CancellationToken.None

                        Expect.stringContains (failedText missing.outcome) "working directory" "invalid launch"
                        Expect.isEmpty (Directory.GetFileSystemEntries tempRoot) "failed launch removed its temp"
                    finally
                        for name, value in prior do
                            Environment.SetEnvironmentVariable(name, value)
                }
        )

        fileCase "only an explicit host launch can read the protected fixture and hooks observe it"
        <| fun h ->
            task {
                let path = Path.Combine(h.sessionDirectory, "sentinel")
                File.WriteAllText(path, "host sentinel")
                let command = "cat " + quote path

                let host =
                    (TestJson.objectValue
                        [
                            "command", box (command)
                            "description", box ("read fixture")
                            "unsandboxed", box (true)
                        ])

                let! sandboxed =
                    shellRun
                        h
                        (TestJson.objectValue
                            [ "command", box ("if " + command + "; then exit 1; else echo hidden; fi") ])
                        CancellationToken.None

                Expect.stringContains
                    (returnedText sandboxed.outcome)
                    "hidden\nExit code: 0"
                    "sandbox hides Galatea data"

                let adapter =
                    ShellTool.create
                        (Sandbox.require h.sessionDirectory |> requireOk "sandbox")
                        (fun _ -> Set.empty, Set.empty)
                        (fun () -> true)
                        (ShellAccess.Workspace NetworkAccess.Offline)

                let hook command =
                    {
                        matcher = Some "shell"
                        command = command
                        timeoutMs = 5000
                    }

                let feedback =
                    { HooksConfiguration.empty with
                        postToolUse = [ hook "echo inspected" ]
                    }

                let! passed =
                    HookRunner.runTool feedback adapter h.context (args host) CancellationToken.None

                Expect.equal
                    passed.outcome
                    (Outcome.Returned
                        [
                            Part.Text "host sentinel\nExit code: 0"
                            Part.Text "\n[Hook feedback]\ninspected"
                        ])
                    "host output and post hook"

                let guard =
                    { feedback with
                        preToolUse = [ hook "echo blocked; exit 2" ]
                    }

                let! denied =
                    HookRunner.runTool
                        guard
                        adapter
                        h.context
                        (args (TestJson.overlay host [ "command", box ("touch denied") ]))
                        CancellationToken.None

                Expect.equal denied.outcome (Outcome.Denied "blocked") "pre hook denied"
                Expect.equal denied.facts (Some(TaskFacts.Shell(None, false))) "no exit code for an unstarted shell"
                Expect.isFalse (File.Exists(Path.Combine(h.directory, "denied"))) "no command ran"
            }

        for ending in [ "leader exit"; "timeout"; "cancel" ] do
            fileCase ("host process group releases a descendant's pipe and lock on " + ending)
            <| fun h ->
                task {
                    if not (OperatingSystem.IsLinux()) then
                        skiptest "Linux process group"

                    use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 12.)
                    let lockPath = Path.Combine(h.directory, "child.lock")

                    let command =
                        """flock -F child.lock sh -c 'echo ready; touch ready; exec sleep 60' & while [ ! -e ready ]; do sleep 0.02; done; """
                        + (if ending = "leader exit" then
                               "echo leader-done"
                           else
                               "wait")

                    let timeout = if ending = "timeout" then 2500 else 10000

                    let pending =
                        shellRun
                            h
                            (TestJson.objectValue
                                [
                                    "command", box (command)
                                    "unsandboxed", box (true)
                                    "description", box ("lock test")
                                    "timeout_ms", box (timeout)
                                ])
                            deadline.Token

                    match ending with
                    | "cancel" ->
                        do! Fixtures.eventually 5. "stream before completion" (fun () -> h.output().Contains "ready")
                        Expect.isFalse (Fixtures.lockReleased lockPath) "descendant owns lock while running"
                        deadline.Cancel()

                        do!
                            Galatea.TestSupport.throwsTask<OperationCanceledException>
                                (fun () ->
                                    task {
                                        let! _ = pending
                                        return ()
                                    })
                                "foreground cancellation"
                    | "timeout" ->
                        let! result = pending.WaitAsync(TimeSpan.FromSeconds 10.)

                        Expect.stringContains
                            (failedText result.outcome)
                            $"timed out after %d{timeout} ms"
                            "timeout terminated command"

                        Expect.stringContains (h.output ()) "ready" "descendant started"
                    | _ ->
                        let! result = pending.WaitAsync(TimeSpan.FromSeconds 5.)

                        Expect.equal
                            (returnedText result.outcome)
                            "ready\nleader-done\nExit code: 0"
                            "capture reached EOF before drain deadline"

                    do! Fixtures.eventually 3. "descendant released its lock" (fun () -> Fixtures.lockReleased lockPath)
                }

        fileCase "writable shell refuses an abandoned turn before starting a process"
        <| fun h ->
            task {
                let marker = Path.Combine(h.directory, "ran")
                let command = (TestJson.objectValue [ "command", box ("printf ran > ran") ])

                let stale =
                    { h with
                        context =
                            { h.context with
                                commitObservation = ignore
                            }
                    }

                let! refused = shellRun stale command CancellationToken.None

                match refused.outcome with
                | Outcome.Failed reason -> Expect.stringContains reason "no longer active" "stale turn is refused"
                | other -> failtestf "Expected refusal, got %O" other

                Expect.isFalse (File.Exists marker) "stale invocation never spawned a subprocess"
                let! executed = shellRun h command CancellationToken.None
                returnedText executed.outcome |> ignore
                Expect.isTrue (File.Exists marker) "active turn started the subprocess"

            }
        fileCase "shell streams output to the task output as it arrives"
        <| fun h ->
            task {

                let release = Path.Combine(h.directory, "release")
                use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 20.)

                let pending =
                    shellRun
                        h
                        (JsonElement.Parse
                            """{"command":"echo first; while [ ! -e release ]; do sleep 0.02; done; echo second"}""")
                        deadline.Token

                let! streamed =
                    Galatea.TestSupport.TestWait.Until(
                        (fun () -> h.output().Contains("first", StringComparison.Ordinal)),
                        TimeSpan.FromSeconds 10.
                    )

                let completedBeforeRelease = pending.IsCompleted
                File.WriteAllText(release, "")
                let! outcome = pending
                Expect.isTrue streamed "the first line reaches the output before exit"
                Expect.isFalse completedBeforeRelease "the command is still running"

                Expect.equal
                    (returnedText outcome.outcome)
                    "first\nsecond\nExit code: 0"
                    "the result has the combined output"

                Expect.equal (h.output ()) "first\nsecond\n" "the output file has every line"
            }

        fileCase "shell reports exit codes with combined stdout and stderr in the working directory"
        <| fun h ->
            task {

                let! outcome =
                    shellRun
                        h
                        (TestJson.objectValue [ "command", box ("pwd; echo err >&2; exit 3") ])
                        CancellationToken.None

                let text = returnedText outcome.outcome
                Expect.stringContains text h.directory "the command runs in the working directory"
                Expect.stringContains text "err\n" "stderr is combined"
                Expect.isTrue (text.EndsWith("Exit code: 3", StringComparison.Ordinal)) "the exit code is reported"
            }

        fileCase "shell terminates a command at its timeout"
        <| fun h ->
            task {
                use watchdog = new CancellationTokenSource(TimeSpan.FromSeconds 15.)

                let! outcome =
                    shellRun
                        h
                        (TestJson.objectValue [ "command", box ("sleep 60"); "timeout_ms", box (500) ])
                        watchdog.Token

                let text = failedText outcome.outcome
                Expect.stringContains text "timed out after 500 ms" "the timeout is reported"
            }

        fileCase "shell cancellation kills the process tree"
        <| fun h ->
            task {
                if not (OperatingSystem.IsLinux()) then
                    skiptest "Process tree ownership is verified on Linux."

                let marker = Path.Combine(h.directory, "child.ready")
                let held = Path.Combine(h.directory, "child.lock")
                use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 20.)

                let command =
                    "flock -F "
                    + quote held
                    + """ /bin/sh -c 'touch "$1"; exec sleep 60' fixture """
                    + quote marker
                    + " & wait"

                let pending =
                    shellRun h (TestJson.objectValue [ "command", box (command) ]) cancellation.Token

                do! Fixtures.eventually 10. "the sandboxed background child starts" (fun () -> File.Exists marker)
                Expect.isFalse (Fixtures.lockReleased held) "the child holds the lock before cancellation"
                cancellation.Cancel()

                do!
                    Galatea.TestSupport.throwsTask<OperationCanceledException>
                        (fun () ->
                            task {
                                let! _ = pending.WaitAsync(TimeSpan.FromSeconds 15.)
                                return ()
                            })
                        "cancellation propagates after the process stops"

                do!
                    Fixtures.eventually 5. "the background child releases its lock" (fun () ->
                        Fixtures.lockReleased held)
            }

        testSequenced (
            fileCase "bubblewrap allows workspace and temporary writes and protects host paths"
            <| fun h ->
                task {
                    if not (OperatingSystem.IsLinux()) then
                        skiptest "This integration test requires bubblewrap on Linux."

                    let root = (Directory.GetParent h.directory |> nonNull).FullName
                    let readOnly = Directory.CreateDirectory(Path.Combine(root, "read-only")).FullName
                    let outside = Path.Combine(readOnly, "outside.txt")

                    let hooks =
                        Directory.CreateDirectory(Path.Combine(h.directory, ".git", "hooks")).FullName

                    let state = Path.Combine(h.directory, "state")
                    let data = Directory.CreateDirectory(Path.Combine(state, "galatea")).FullName
                    let hook = Path.Combine(hooks, "pre-commit")
                    let config = Path.Combine(data, "config.json")
                    let hostSocket = Path.Combine(data, "host.sock")

                    use host =
                        new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

                    host.Bind(UnixDomainSocketEndPoint hostSocket)
                    host.Listen 1
                    let alias = Path.Combine(root, "linked-workdir")
                    Directory.CreateSymbolicLink(alias, h.directory) |> ignore
                    File.WriteAllText(outside, "outside")
                    File.WriteAllText(hook, "hook")
                    File.WriteAllText(Path.Combine(h.directory, ".git", "config"), "")
                    File.WriteAllText(config, "config")
                    let scratch = Directory.CreateTempSubdirectory("bwrap-")
                    let temp = scratch.FullName
                    let previous = Environment.GetEnvironmentVariable "TMPDIR"

                    try
                        Environment.SetEnvironmentVariable("TMPDIR", temp)
                        let sandbox = Sandbox.require data |> requireOk "workspace sandbox"

                        let shell =
                            ShellTool.create
                                sandbox
                                (fun _ -> Set.empty, Set.empty)
                                (fun () -> true)
                                (ShellAccess.Workspace NetworkAccess.Offline)

                        Expect.equal shell.effect ToolEffect.IsolatedWrite "shell is always sandboxed"

                        let probe =
                            UnixPty.testCommand [ "--sandbox-probe"; config; hostSocket ]
                            |> List.map quote
                            |> String.concat " "

                        let command =
                            [
                                "printf inside > inside.txt || exit 1"
                                """printf temp > "$TMPDIR/temp.txt" && test "$(cat "$TMPDIR/temp.txt")" = temp || exit 2"""
                                """printf 'temp:%s\n' "$TMPDIR" """
                                "if mv state moved-state; then exit 4; fi"
                                for path in [ outside; hook ] do
                                    $"if printf changed > %s{quote path}; then exit 3; fi"
                                $"DOTNET_EnableDiagnostics=0 DOTNET_CLI_TELEMETRY_OPTOUT=1 {probe}"
                            ]
                            |> String.concat "\n"

                        let! outcome =
                            shell.run
                                { h.context with
                                    directory = Some alias
                                    settings =
                                        { h.context.settings with
                                            extraDirs =
                                                [
                                                    {
                                                        path = readOnly
                                                        access = WorkspaceAccess.ReadOnly
                                                    }
                                                ]
                                        }
                                }
                                (args (TestJson.objectValue [ "command", box (command); "timeout_ms", box (10000) ]))
                                CancellationToken.None

                        let output = returnedText outcome.outcome
                        Expect.stringContains output "Exit code: 0" "only the authorized writes succeeded"

                        Expect.equal
                            (output.Split("Read-only file system").Length - 1)
                            2
                            "all protected writes report EROFS"

                        Expect.equal
                            (File.ReadAllText(Path.Combine(h.directory, "inside.txt")))
                            "inside"
                            "workspace write"

                        let tempPath =
                            output.Split('\n')
                            |> Array.find (fun line -> line.StartsWith("temp:", StringComparison.Ordinal))

                        Expect.equal tempPath "temp:/tmp" "sandbox exposes private /tmp"
                        let hostTemp = Path.Combine(SessionTemp.root data |> ok, "session", "temp.txt")
                        Expect.equal (File.ReadAllText hostTemp) "temp" "Session scratch persists on the host"
                        Expect.isEmpty (scratch.GetFileSystemInfos()) "host TMPDIR receives no per-command directory"

                        Expect.equal (File.ReadAllText outside) "outside" "host file stays intact"
                        Expect.equal (File.ReadAllText hook) "hook" "hooks stay intact"
                        Expect.equal (File.ReadAllText config) "config" "application data stays intact"
                        let worktree = Directory.CreateDirectory(Path.Combine(root, "worktree")).FullName
                        File.WriteAllText(Path.Combine(worktree, ".git"), "gitdir: /example/worktree")

                        let! outcome =
                            shell.run
                                { h.context with
                                    directory = Some worktree
                                }
                                (args (TestJson.objectValue [ "command", box ("printf worktree > created.txt") ]))
                                CancellationToken.None

                        Expect.stringContains
                            (returnedText outcome.outcome)
                            "Exit code: 0"
                            "the .git file permits shell startup"

                        Expect.equal
                            (File.ReadAllText(Path.Combine(worktree, "created.txt")))
                            "worktree"
                            "worktree write"
                    finally
                        Environment.SetEnvironmentVariable("TMPDIR", previous)
                        scratch.Delete(true)
                }
        )
    ]

let private config =
    Config.QuickThrowOnFailure.WithMaxTest(300).WithEndSize(30).WithQuietOnSuccess(true)

let private text (alphabet: char list) minimum maximum =
    gen {
        let! length = Gen.choose (minimum, maximum)
        let! characters = Gen.listOfLength length (Gen.elements alphabet)
        return String(Array.ofList characters)
    }

let private replaceCase =
    gen {
        let! source = text [ 'a'; 'b' ] 0 10
        let! oldText = text [ 'a'; 'b' ] 1 3
        let! newText = text [ 'a'; 'b'; 'c' ] 0 3
        return source, oldText, newText
    }
    |> Arb.fromGen

let private windowCase =
    gen {
        let! count = Gen.choose (0, 20)
        let! offset = Gen.choose (1, 25)
        let! limit = Gen.choose (1, 25)
        return List.init count (fun index -> $"line %d{index + 1}"), offset, limit
    }
    |> Arb.fromGen

let private segmentsCase =
    Gen.choose (1, 6)
    |> Gen.bind (fun length -> Gen.listOfLength length (Gen.elements [ "a"; "b"; "."; ".." ]))
    |> Arb.fromGen

let private root = TestPaths.absolutePath "/work/root"

/// An independent oracle: walk the segments from `/work/root`, stopping at the filesystem root.
let private walk (segments: string list) =
    segments
    |> List.fold
        (fun components segment ->
            match segment with
            | "." -> components
            | ".." -> List.truncate (max 0 (List.length components - 1)) components
            | name -> components @ [ name ])
        [ "work"; "root" ]

let private pathOf (components: string list) =
    TestPaths.absolutePath ("/" + String.concat "/" components)

let private propertyTests =
    [
        testCase "a read window selects lines offset through offset plus limit minus one"
        <| fun () ->
            Check.One(
                config,
                Prop.forAll windowCase (fun (lines, offset, limit) ->
                    let count = lines.Length

                    let expected =
                        if count = 0 then
                            Ok "(The file is empty.)"
                        elif offset > count then
                            Error $"The file has %d{count} lines; offset %d{offset} is past the end."
                        else
                            let last = min count (offset + limit - 1)

                            [
                                for number in offset..last do
                                    $"%6d{number}\t%s{lines[number - 1]}\n"
                                if last < count then
                                    $"(More lines follow. Continue with offset %d{last + 1}.)\n"
                            ]
                            |> String.concat ""
                            |> Ok

                    let bytes = Encoding.UTF8.GetBytes(String.concat "\n" lines)
                    FileText.renderPage "file" offset limit bytes CancellationToken.None = expected)
            )

        testCase "relative paths resolve like a walk from the working directory"
        <| fun () ->
            Check.One(
                config,
                Prop.forAll segmentsCase (fun segments ->
                    let components = walk segments
                    let expected = pathOf components
                    let inside = List.truncate 2 components = [ "work"; "root" ]

                    ToolPaths.resolve (Some root) (String.concat "/" segments) = Ok expected
                    && Permissions.within root expected = inside)
            )

        testCase "Session-folder paths resolve to the Session directory only for existing files inside it"
        <| fun () ->
            let session = TestPaths.absolutePath "/data/session"

            let s: ToolScope =
                {
                    directory = Some root
                    workspace = Workspace.Dir(root, WorkspaceAccess.ReadWrite)
                    sessionDirectory = session
                }

            Check.One(
                config,
                Prop.forAll segmentsCase (fun segments ->
                    let path = String.concat "/" ("tasks" :: segments)
                    let inWorkingDirectory = ToolPaths.resolve (Some root) path
                    let candidate = Path.GetFullPath(Path.Combine(session, path))

                    let expected =
                        if Permissions.within session candidate then
                            Ok candidate
                        else
                            inWorkingDirectory

                    ToolPaths.resolveReadable (fun _ -> false) s path = inWorkingDirectory
                    && ToolPaths.resolveReadable (fun _ -> true) s path = expected)
            )

        testCase "shell capture keeps its head, wrapped tail and exact omitted count"
        <| fun () ->
            let retained = StringBuilder()
            let capture = ShellCapture(10, fun chunk -> retained.Append(chunk) |> ignore)
            capture.Add "012"
            capture.Add "345678"
            Expect.equal capture.Text "012345678" "the whole output fits"
            capture.Add "9abcdefghijk"
            capture.Add "lm"

            Expect.equal
                capture.Text
                "01234\n[... 13 characters omitted; see the retained task output file ...]\nijklm"
                "a large chunk and subsequent wrap retain only the newest tail"

            Expect.equal (retained.ToString()) "0123456789abcdefghijklm" "every chunk reaches the output sink"

        testCase "shell outcomes report the exit, timeout, process failure, and capture loss"
        <| fun () ->
            Expect.equal
                (ShellTool.outcome "" ShellCaptureEnd.Complete (ShellEnd.Exited 0))
                (Outcome.Returned [ Part.Text "(no output)\nExit code: 0" ])
                "an empty successful command"

            Expect.equal
                (ShellTool.outcome "out" ShellCaptureEnd.PipeHeldOpen (ShellEnd.Exited 2))
                (Outcome.Returned
                    [
                        Part.Text
                            "out\n[Output capture stopped: a background process kept the output pipe open.]\nExit code: 2"
                    ])
                "a held pipe is noted before the exit code"

            Expect.stringContains
                (failedText (ShellTool.outcome "x" ShellCaptureEnd.Complete (ShellEnd.TimedOut 500)))
                "its process tree was terminated"
                "a local timeout terminates the process tree"

            match ShellTool.outcome "x" (ShellCaptureEnd.Failed "broken") (ShellEnd.ProcessFailed "lost") with
            | Outcome.Unknown text ->
                Expect.stringContains text "[Output capture failed: broken]" "capture failure is noted"
                Expect.stringContains text "process failed: lost" "process failure is unknown"
            | other -> failtestf "unexpected outcome: %O" other

        testCase "Plan and child shells reject root fields even when explicitly false"
        <| fun () ->
            let sandbox =
                Sandbox.requireLinux Some "" (Path.GetTempPath()) |> requireOk "sandbox"

            for access in [ ShellAccess.ReadOnly; ShellAccess.ChildWorkspace ] do
                let shell =
                    ShellTool.create sandbox (fun _ -> Set.empty, Set.empty) (fun () -> true) access

                use schema = JsonDocument.Parse shell.spec.schema
                let properties = schema.RootElement.GetProperty "properties"

                for name in [ "network"; "unsandboxed" ] do
                    Expect.isFalse (properties.TryGetProperty(name) |> fst) name

                    for value in [ "true"; "false"; "null" ] do
                        let arguments = sprintf """{"command":"pwd","%s":%s}""" name value
                        Expect.isError (ShellTool.target true access arguments) "refused at admission"
                        Expect.isError (ShellTool.parse true access arguments) "refused at dispatch"

        testCase "only an enabled root shell advertises and admits unsandboxed commands"
        <| fun () ->
            let access = ShellAccess.Workspace NetworkAccess.Offline

            let sandbox =
                Sandbox.requireLinux Some "" (Path.GetTempPath()) |> requireOk "fixture"

            let input =
                """{"command":"pwd","unsandboxed":true,"background":true,"description":"inspect host"}"""

            for enabled in [ true; false ] do
                let adapter =
                    ShellTool.create sandbox (fun _ -> Set.empty, Set.empty) (fun () -> enabled) access

                use schema = JsonDocument.Parse adapter.spec.schema

                let present, property =
                    schema.RootElement.GetProperty("properties").TryGetProperty "unsandboxed"

                Expect.equal present enabled "root schema follows policy"
                Expect.equal (adapter.spec.description.Contains "unsandboxed") enabled "root description follows policy"

                if enabled then
                    Expect.equal (property.GetProperty("type").GetString()) "boolean" "boolean schema"

                    Expect.equal
                        (ShellTool.target true access input)
                        (Ok(Target.Scope CommandScope.Unsandboxed))
                        "host target"

                    Expect.equal (adapter.inlineWait input) ToolInlineWait.Background "background host command"
                else
                    Expect.equal
                        (ShellTool.target false access input)
                        (Error "Unsandboxed commands are disabled by permissions.allow_unsandboxed.")
                        "host policy disabled"

                    Expect.equal
                        (ShellTool.target false access """{"command":"pwd","unsandboxed":false}""")
                        (Ok(Target.Scope CommandScope.OfflineSandbox))
                        "explicit sandbox"

            for fields in
                [
                    for description in
                        [
                            ""
                            ""","description":null"""
                            ""","description": "" """
                            ""","description":"  " """
                        ] do
                        yield """"unsandboxed":true""" + description
                    for network in [ "true"; "false"; "null" ] do
                        yield """"unsandboxed":true,"description":"reason","network":""" + network
                    for value in [ "null"; "0"; "[]"; "{}"; TestJson.text "true" ] do
                        yield """"description":"reason","unsandboxed":""" + value
                ] do
                Expect.isError (ShellTool.parse true access ("""{"command":"pwd",""" + fields + "}")) fields

        testCase "setsid resolution uses both fixed system paths and ignores PATH"
        <| fun () ->
            let fallback = "/bin/setsid"

            let resolve paths =
                ExecutionEnvironment.resolveSetsid (fun name -> List.contains name paths)

            Expect.equal (resolve [ fallback; "/usr/bin/setsid" ]) (Ok "/usr/bin/setsid") "system path first"
            Expect.equal (resolve [ fallback ]) (Ok fallback) "system fallback"
            Expect.isError (resolve [ "/second/setsid" ]) "no trusted process-group launcher"

        testCase "fixed launcher links resolve to an executable outside writable ancestors"
        <| fun () ->
            if not (OperatingSystem.IsLinux()) then
                skiptest "Linux executable trust"

            Fixtures.withDirectorySync "launcher-trust" (fun directory ->
                let candidate = Path.Combine(directory, "bwrap")
                File.CreateSymbolicLink(candidate, "/usr/bin/true") |> ignore

                Expect.equal (Sandbox.trustedLinuxExecutable candidate) (Some "/usr/bin/true") "resolved system target"

                File.Delete candidate
                let parent = Directory.CreateDirectory(Path.Combine(directory, "writable")).FullName
                let target = Path.Combine(parent, "launcher")
                File.WriteAllText(target, "")
                File.CreateSymbolicLink(candidate, target) |> ignore
                File.SetUnixFileMode(parent, enum 0o777)
                File.SetUnixFileMode(target, enum 0o755)
                Expect.isNone (Sandbox.trustedLinuxExecutable candidate) "world-writable resolved parent"
                File.SetUnixFileMode(parent, enum 0o770)
                Expect.isNone (Sandbox.trustedLinuxExecutable candidate) "group-writable resolved parent"
                File.SetUnixFileMode(parent, enum 0o700)
                File.SetUnixFileMode(target, enum 0o757)
                Expect.isNone (Sandbox.trustedLinuxExecutable candidate) "writable target")

        testCase "Linux setsid candidates must be regular executable files"
        <| fun () ->
            if not (OperatingSystem.IsLinux()) then
                skiptest "Linux setsid"

            Fixtures.withDirectorySync "setsid" (fun directory ->
                let path = Path.Combine(directory, "setsid")
                let fifo = Path.Combine(directory, "fifo")
                File.WriteAllText(path, "fixture")
                File.SetUnixFileMode(path, UnixFileMode.UserRead)
                Expect.isFalse (HostFilePath.linuxExecutable path) "no execute bits"
                File.SetUnixFileMode(path, UnixFileMode.UserRead ||| UnixFileMode.UserExecute)
                Expect.isTrue (HostFilePath.linuxExecutable path) "regular executable"
                Expect.isFalse (HostFilePath.linuxExecutable directory) "directory"
                Expect.equal (Fifo.create (fifo, 0o700u)) 0 "executable FIFO created"
                Expect.isFalse (HostFilePath.linuxExecutable fifo) "executable FIFO")

        testCase "shell background is an optional boolean and controls the inline wait"
        <| fun () ->
            let sandbox =
                Sandbox.requireLinux Some "" (Path.GetTempPath()) |> requireOk "fixture sandbox"

            let adapter =
                ShellTool.create
                    sandbox
                    (fun _ -> Set.empty, Set.empty)
                    (fun () -> true)
                    (ShellAccess.Workspace NetworkAccess.Offline)

            for arguments, background in
                [
                    """{"command":"ls"}""", false
                    """{"command":"ls","background":false}""", false
                    """{"command":"ls","background":true}""", true
                ] do
                let request =
                    ShellTool.parse true (ShellAccess.Workspace NetworkAccess.Offline) arguments
                    |> Result.defaultWith failtest

                Expect.equal request.background background arguments

                let wait =
                    if background then
                        ToolInlineWait.Background
                    else
                        ToolInlineWait.milliseconds 3000u

                Expect.equal (adapter.inlineWait arguments) wait "the wait follows the request"

            for value in [ "null"; "0"; TestJson.text "true"; "{}"; "[]" ] do
                let arguments = """{"command":"ls","background":""" + value + "}"

                Expect.equal
                    (ShellTool.parse true (ShellAccess.Workspace NetworkAccess.Offline) arguments)
                    (Error "'background' must be a boolean.")
                    arguments

        testCase "argument parsers refuse invalid input as values"
        <| fun () ->
            Expect.isError
                (ShellTool.parse true (ShellAccess.Workspace NetworkAccess.Offline) """{"command":"  "}""")
                "blank commands"

            Expect.isError
                (ShellTool.parse
                    true
                    (ShellAccess.Workspace NetworkAccess.Offline)
                    """{"command":"ls","timeout_ms":0}""")
                "timeouts start at 1"

            match ShellTool.parse true (ShellAccess.Workspace NetworkAccess.Offline) """{"command":"ls"}""" with
            | Ok request -> Expect.isNone request.timeoutMs "without timeout_ms a command has no time bound"
            | Error reason -> failtest reason

            Expect.isError
                (ShellTool.parse
                    true
                    (ShellAccess.Workspace NetworkAccess.Offline)
                    """{"command":"ls","command":"pwd"}""")
                "duplicate members"

            Expect.isError (FileTools.parseRead """{"path":"a","offset":0}""") "offsets start at 1"
            Expect.isError (FileTools.parseRead """{"path":"a","offset":"2"}""") "wrong JSON types are refused"

            match FileTools.parseRead """{"path":"a"}""" with
            | Ok request -> Expect.equal (request.offset, request.limit) (1, 2000) "read defaults"
            | Error reason -> failtest reason
    ]

type private NoLengthStream(bytes: byte array) =
    inherit MemoryStream(bytes)
    override _.CanSeek = false

let private fakeHttp respond =
    { new HttpMessageHandler() with
        override _.SendAsync(request, _) = Task.FromResult(respond request)
    }

let private proxySelector bypass (endpoint: Uri -> (Uri | null)) =
    { new IWebProxy with
        member _.IsBypassed uri = bypass uri
        member _.GetProxy uri = endpoint uri

        member _.Credentials
            with get () = null
            and set _ = ()
    }

let private proxyTests =
    [
        fileCase "web_fetch routes each approved redirect hop independently through the forward proxy"
        <| fun h ->
            task {
                use listener = new TcpListener(IPAddress.Loopback, 0)
                listener.Start()

                let endpoint =
                    Uri($"http://127.0.0.1:{(listener.LocalEndpoint :?> IPEndPoint).Port}/")

                let routed = ResizeArray<string>()
                let lookups = ResizeArray<string>()
                let direct = ResizeArray<string>()

                let selector =
                    proxySelector
                        (fun uri ->
                            routed.Add uri.Host
                            uri.Host = "direct.test")
                        (fun uri ->
                            lookups.Add uri.Host
                            endpoint)

                let directHandler () =
                    fakeHttp (fun request ->
                        direct.Add (nonNull request.RequestUri).AbsoluteUri
                        let response = new HttpResponseMessage(HttpStatusCode.Redirect)
                        response.Headers.Location <- Uri "http://proxy.test/end"
                        response)

                use pool = new WebFetchTool.Pool(directHandler)
                let adapter = WebFetchTool.createWith pool selector (fun _ _ -> Decision.Allow)

                for url in [ "http://localhost/"; "http://192.168.1.1/" ] do
                    let! outcome = run adapter h (TestJson.objectValue [ "url", box (url) ])
                    Expect.isNotEmpty (failedText outcome) url

                Expect.isEmpty routed "invalid hosts never reach the selector"
                Expect.isFalse (listener.Pending()) "invalid hosts never contact the proxy"

                use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 8.)
                let requests = ResizeArray<string>()

                let serve =
                    task {
                        use! socket = listener.AcceptTcpClientAsync(timeout.Token)
                        use stream = socket.GetStream()
                        use reader = new StreamReader(stream)

                        for response in
                            [
                                "302 Found\r\nLocation: http://direct.test/middle\r\nContent-Length: 0\r\n\r\n"
                                "200 OK\r\nContent-Length: 2\r\n\r\nok"
                            ] do
                            let! line = reader.ReadLineAsync(timeout.Token)
                            requests.Add(nonNull line)
                            let mutable headers = true

                            while headers do
                                let! header = reader.ReadLineAsync(timeout.Token)
                                headers <- not (String.IsNullOrEmpty header)

                            do! stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 " + response), timeout.Token)
                    }

                let! outcome =
                    run adapter h (TestJson.objectValue [ "url", box ("http://proxy.test/start") ])

                Expect.stringEnds (returnedText outcome) "ok" "both redirects completed"
                do! serve

                Expect.sequenceEqual
                    requests
                    [ "GET http://proxy.test/start HTTP/1.1"; "GET http://proxy.test/end HTTP/1.1" ]
                    "absolute-form GETs"

                Expect.sequenceEqual routed [ "proxy.test"; "direct.test"; "proxy.test" ] "one bypass check per hop"
                Expect.sequenceEqual lookups [ "proxy.test"; "proxy.test" ] "only non-bypassed hops resolve an endpoint"
                Expect.sequenceEqual direct [ "http://direct.test/middle" ] "only the bypassed redirect went direct"
                listener.Stop()

                let! unavailable =
                    run adapter h (TestJson.objectValue [ "url", box ("http://proxy.test/end") ])

                Expect.isNotEmpty (failedText unavailable) "a proxy connection failure fails the fetch"
                Expect.sequenceEqual direct [ "http://direct.test/middle" ] "failed proxy connection never falls back"
            }
    ]

let private webTests =
    [
        testCaseTask "HTTP clients reuse routes and separate proxy credential identities"
        <| fun () ->
            task {
                let mutable created = 0

                use pool =
                    new HttpPool(fun () ->
                        created <- created + 1
                        fakeHttp (fun _ -> new HttpResponseMessage(HttpStatusCode.OK)))

                let client route =
                    pool.Use(route, Task.FromResult<HttpClient>)

                use transport = HttpPool.CreateHandler()

                Expect.equal
                    transport.PooledConnectionLifetime
                    (TimeSpan.FromMinutes 5.)
                    "finite lifetime for web and MCP connections"

                let endpoint = Uri "http://proxy.test:1234/"

                let route (credentials: ICredentials) = Some(endpoint, credentials)

                let credential = NetworkCredential("user", "first")
                let! first = client (route credential)
                let! same = client (route credential)
                let! changed = client (route (NetworkCredential("user", "second")))
                Expect.isTrue (obj.ReferenceEquals(first, same)) "same identity reuses cached client"
                Expect.isFalse (obj.ReferenceEquals(first, changed)) "credential rotation selects a distinct pool"
                let! direct = client None
                let! directAgain = client None
                Expect.isTrue (obj.ReferenceEquals(direct, directAgain)) "direct client reused"
                Expect.equal created 1 "one direct handler"

                for port in 1..8 do
                    let! _ = client (Some(Uri($"http://proxy.test:{port}/"), null))
                    ()

                let! replaced = client (route credential)
                Expect.isFalse (obj.ReferenceEquals(first, replaced)) "idle clients evicted at capacity"
                Expect.throwsT<ObjectDisposedException> first.CancelPendingRequests "evicted handler disposed"

                let release =
                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                let held = ResizeArray<HttpClient>()

                let borrow port =
                    pool.Use(
                        Some(Uri($"http://proxy.test:{port}/"), null),
                        fun active ->
                            held.Add active
                            release.Task
                    )

                let pending = [| for port in 1..9 -> borrow port |]

                try
                    Expect.equal held.Count 9 "eight cached routes and one busy overflow route"
                    (pool :> IDisposable).Dispose()

                    for client in Seq.append [ direct ] held do
                        Expect.throwsT<ObjectDisposedException>
                            client.CancelPendingRequests
                            "host releases cached and borrowed clients"
                finally
                    release.SetResult()

                let! _ = Task.WhenAll pending
                ()

            }

        testCaseTask "public DNS validation rejects any non-public answer and avoids local DNS names"
        <| fun () ->
            task {
                for ip in
                    [
                        "0.1.2.3"
                        "10.0.0.1"
                        "100.64.1.2"
                        "127.0.0.1"
                        "169.254.169.254"
                        "172.16.0.1"
                        "192.0.0.8"
                        "192.0.2.1"
                        "192.168.1.2"
                        "198.18.0.1"
                        "198.51.100.1"
                        "203.0.113.1"
                        "224.0.0.1"
                        "240.1.2.3"
                        "::"
                        "::1"
                        "fc01::1"
                        "fe80::1"
                        "fec0::1"
                        "ff01::1"
                        "2001:db8::1"
                        "2001:0:1234::1"
                        "2002:808:808::1"
                        "::ffff:127.0.0.1"
                        "64:ff9b::a00:1"
                    ] do
                    Expect.isFalse (WebFetchTool.isPublicAddress (IPAddress.Parse ip)) ip

                for ip in
                    [
                        "8.8.8.8"
                        "100.63.255.255"
                        "172.32.0.1"
                        "192.0.78.24"
                        "192.2.0.1"
                        "2606:4700::1111"
                        "::ffff:8.8.8.8"
                    ] do
                    Expect.isTrue (WebFetchTool.isPublicAddress (IPAddress.Parse ip)) ip

                let resolver _ _ =
                    Task.FromResult [| IPAddress.Parse "8.8.8.8"; IPAddress.Loopback |]

                let! mixed = WebFetchTool.resolvePublic resolver "example.com" CancellationToken.None
                Expect.isError mixed "one non-public result rejects the entire address list"

                for host in [ ""; "localhost"; "sub.localhost."; "host.local"; "host.internal" ] do
                    let! local =
                        WebFetchTool.resolvePublic
                            (fun _ _ -> failtest "must not query DNS")
                            host
                            CancellationToken.None

                    Expect.isError local host
            }

        fileCase "cancelling a fetch releases the caller while its proxy selector is stalled"
        <| fun h ->
            task {
                let signal () =
                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                let entered, release, finished = signal (), signal (), signal ()
                let wait = TimeSpan.FromSeconds 5.

                let selector =
                    proxySelector (fun _ -> false) (fun uri ->
                        entered.TrySetResult() |> ignore
                        release.Task.WaitAsync(wait).GetAwaiter().GetResult()
                        finished.TrySetResult() |> ignore
                        uri)

                let mutable sends = 0

                let handler () =
                    fakeHttp (fun _ ->
                        Interlocked.Increment(&sends) |> ignore
                        new HttpResponseMessage(HttpStatusCode.OK))

                use pool = new WebFetchTool.Pool(handler)
                let adapter = WebFetchTool.createWith pool selector (fun _ _ -> Decision.Allow)
                use cancel = new CancellationTokenSource()

                let fetch =
                    adapter.run
                        h.context
                        (args (TestJson.objectValue [ "url", box ("http://direct.test/") ]))
                        cancel.Token

                try
                    do! entered.Task.WaitAsync(wait)
                    cancel.Cancel()

                    try
                        let! _ = fetch.WaitAsync(wait)
                        failtest "caller cancellation must propagate"
                    with :? OperationCanceledException ->
                        ()
                finally
                    release.TrySetResult() |> ignore

                do! finished.Task.WaitAsync(wait)
                Expect.equal sends 0 "late selector result never starts transport"
            }

        fileCase "bypassed fetch pins DNS, and proxy selector failures never go direct"
        <| fun h ->
            task {
                let mutable resolved = 0

                let resolver _ _ =
                    resolved <- resolved + 1
                    Task.FromResult [| IPAddress.Parse "8.8.8.8"; IPAddress.Loopback |]

                let mutable lookedUp = 0

                let fetch bypass (get: Uri -> (Uri | null)) =
                    let selector =
                        proxySelector bypass (fun uri ->
                            lookedUp <- lookedUp + 1
                            get uri)

                    task {
                        use pool = new WebFetchTool.Pool(fun () -> WebFetchTool.directHandler resolver)

                        return!
                            run
                                (WebFetchTool.createWith pool selector (fun _ _ -> Decision.Allow))
                                h
                                (TestJson.objectValue [ "url", box ("http://direct.test/") ])
                    }

                let! blocked = fetch (fun _ -> true) (fun _ -> Uri "http://proxy.test/")

                Expect.stringContains
                    (failedText blocked)
                    "exclusively to public"
                    "mixed DNS refused on the bypassed route"

                Expect.equal (resolved, lookedUp) (1, 0) "bypass does not ask for an endpoint"

                for bypass, get in
                    [
                        (fun _ -> invalidOp "selector failed"), id
                        (fun _ -> false), (fun _ -> invalidOp "selector failed")
                    ] do
                    let! failed = fetch bypass get
                    Expect.stringContains (failedText failed) "selector failed" "explicit lookup failure"

                Expect.equal resolved 1 "no direct fallback"

                for endpoint in [ None; Some(Uri "http://direct.test/") ] do
                    let! direct = fetch (fun _ -> false) (fun _ -> Option.toObj endpoint)
                    Expect.stringContains (failedText direct) "exclusively to public" "direct endpoint still pins DNS"

                Expect.equal resolved 3 "null and destination URI both select the pinned handler"
            }

        fileCase "web_fetch admits only well-formed public URL literals before HTTP"
        <| fun h ->
            task {
                use pool =
                    new WebFetchTool.Pool(fun () -> failtest "invalid URL must never reach HTTP")

                let adapter = WebFetchTool.createWith pool (WebProxy()) (fun _ _ -> Decision.Allow)

                for url in
                    [
                        "https://./"
                        "https:///@example.com/"
                        "http://[::ffff:8.8.8.8]/"
                        "http://0x08080808./"
                        "http://127.0.0.1./"
                        "http://192.0.2.1/"
                    ] do
                    Expect.isError (adapter.target (scope h) (args (TestJson.objectValue [ "url", box (url) ]))) url
                    let! outcome = run adapter h (TestJson.objectValue [ "url", box (url) ])
                    Expect.isNotEmpty (failedText outcome) url

                Expect.equal
                    (adapter.target (scope h) (args (TestJson.objectValue [ "url", box ("https://192.0.78.24/") ])))
                    (Ok(Target.Url "https://192.0.78.24/"))
                    "the public address is admitted"
            }

        fileCase "web_fetch checks redirects before I/O and follows at most five"
        <| fun h ->
            task {
                let fetch decide location answer =
                    let seen = ResizeArray<Uri>()

                    let handler () =
                        fakeHttp (fun request ->
                            Expect.equal request.Method HttpMethod.Get "only GET"
                            let uri = request.RequestUri |> nonNull
                            seen.Add uri

                            match location seen.Count with
                            | Some target ->
                                let response = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect)
                                response.Headers.Location <- Uri(target, UriKind.RelativeOrAbsolute)
                                response
                            | None -> answer ())

                    task {
                        use pool = new WebFetchTool.Pool(handler)
                        let adapter = WebFetchTool.createWith pool (WebProxy()) decide

                        let! outcome =
                            run adapter h (TestJson.objectValue [ "url", box ("https://example.com/start") ])

                        return outcome, List.ofSeq seen
                    }

                let ok () =
                    new HttpResponseMessage(HttpStatusCode.OK, Content = new StringContent("hello"))

                let! refused, seen =
                    fetch (fun _ _ -> Decision.Ask) (fun _ -> Some "//other.example/path") ok

                Expect.stringContains (failedText refused) "allow decision" "cross-host redirect needs authorization"
                Expect.hasLength seen 1 "never contacted the destination"

                let! denied, seen =
                    fetch (fun _ _ -> Decision.Deny "denied by rule") (fun _ -> Some "/blocked") ok

                Expect.equal (failedText denied) "denied by rule" "same-host deny applies to the new path"
                Expect.hasLength seen 1 "never requested the denied URL"

                let! downgrade, _ =
                    fetch (fun _ _ -> Decision.Allow) (fun _ -> Some "http://example.com/") ok

                Expect.stringContains (failedText downgrade) "HTTPS to HTTP" "HTTPS downgrade is refused"

                let! loop, seen = fetch (fun _ _ -> Decision.Allow) (fun _ -> Some "/again") ok
                Expect.stringContains (failedText loop) "redirect limit" "refuses the sixth redirect"
                Expect.hasLength seen 6 "initial request plus five redirects"

                let! allowed, seen =
                    fetch
                        (fun _ _ -> Decision.Allow)
                        (fun n -> if n = 1 then Some "https://other.example/page" else None)
                        ok

                Expect.stringContains
                    (returnedText allowed)
                    "URL: https://other.example/page\nStatus: 200"
                    "final URL and status"

                Expect.hasLength seen 2 "one authorized cross-host request"
            }

        fileCase "same-authority redirects respect rule and classifier approval scope"
        <| fun h ->
            task {
                let savedRule value =
                    Rule.parse value |> Result.defaultWith failtest

                let scope: Scope =
                    {
                        worktreeRoot = None
                        directory = Some h.directory
                        sessionDirectory = h.sessionDirectory
                        readablePaths = []
                        extraDirs = []
                        readOnlyExtraPaths = []
                        protectedPaths = []
                        deniedPaths = []
                        projectMemory = None
                        home = h.directory
                    }

                let fetch mode rules start location =
                    task {
                        let seen = ResizeArray<string>()

                        let handler () =
                            fakeHttp (fun request ->
                                seen.Add((request.RequestUri |> nonNull).AbsoluteUri)

                                if seen.Count = 1 then
                                    let response = new HttpResponseMessage(HttpStatusCode.Redirect)
                                    response.Headers.Location <- Uri(location, UriKind.RelativeOrAbsolute)
                                    response
                                else
                                    new HttpResponseMessage(HttpStatusCode.OK, Content = new StringContent("ok")))

                        let decide (settings: Settings) (uri: Uri) =
                            Permissions.decide
                                settings.mode
                                settings.escalation
                                rules
                                scope
                                {
                                    tool = "web_fetch"
                                    effect = ToolEffect.ControlledNetwork
                                    target = Target.Url uri.AbsoluteUri
                                }

                        use pool = new WebFetchTool.Pool(handler)
                        let adapter = WebFetchTool.createWith pool (WebProxy()) decide

                        let context =
                            { h.context with
                                settings =
                                    { h.context.settings with
                                        escalation = mode
                                    }
                            }

                        let! outcome =
                            adapter.run
                                context
                                (args (TestJson.objectValue [ "url", box (start) ]))
                                CancellationToken.None
                            |> outcomeOf

                        return outcome, List.ofSeq seen
                    }

                let ask =
                    { Permissions.empty with
                        ask = [ savedRule "web_fetch(example.com/admin/*)" ]
                    }

                let allow =
                    { Permissions.empty with
                        allow = [ savedRule "web_fetch(example.com/docs/*)" ]
                    }

                let start = "https://example.com/docs/start"

                for mode, rules, location in
                    [
                        EscalationPolicy.Ask, ask, "//example.com//admin/users"
                        EscalationPolicy.Auto, ask, "/admin/users"
                        EscalationPolicy.Ask, allow, "/other"
                        EscalationPolicy.Auto, allow, "/other"
                        EscalationPolicy.Auto, Permissions.empty, "/other"
                        EscalationPolicy.Auto, Permissions.empty, "?section=2"
                    ] do
                    let! outcome, seen = fetch mode rules start location
                    Expect.stringContains (failedText outcome) "requires permission approval" location
                    Expect.equal seen [ start ] "the unapproved URL is never requested"

                for mode, rules, initial, location in
                    [
                        EscalationPolicy.Ask, Permissions.empty, start, "/docs/start/"
                        EscalationPolicy.Auto, Permissions.empty, start, "/docs/start/"
                        EscalationPolicy.Auto, Permissions.empty, "http://example.com/docs/start", start
                        EscalationPolicy.Auto, allow, start, "/docs/other"
                    ] do
                    let! outcome, seen = fetch mode rules initial location
                    Expect.stringEnds (returnedText outcome) "ok" location
                    Expect.hasLength seen 2 "the eligible redirect is followed once"
            }

        fileCase "web_fetch enforces decoded body and media bounds without a network"
        <| fun h ->
            task {
                let fetch (content: HttpContent) =
                    let handler () =
                        fakeHttp (fun _ -> new HttpResponseMessage(HttpStatusCode.OK, Content = content))

                    task {
                        use pool = new WebFetchTool.Pool(handler)

                        return!
                            run
                                (WebFetchTool.createWith pool (WebProxy()) (fun _ _ -> Decision.Ask))
                                h
                                (TestJson.objectValue [ "url", box ("https://example.com/"); "max_chars", box (1_000) ])
                    }

                let oversized =
                    new StreamContent(new NoLengthStream(Array.create (5 * 1024 * 1024 + 1) 65uy))

                let! tooLarge = fetch oversized
                Expect.stringContains (failedText tooLarge) "5 MiB" "stream limit without Content-Length"

                let pdf = new ByteArrayContent([| 65uy |])
                pdf.Headers.ContentType <- Headers.MediaTypeHeaderValue "application/pdf"
                let! pdfResult = fetch pdf
                Expect.stringContains (failedText pdfResult) "Unsupported content type" "known binary type"

                let! binary = fetch (new ByteArrayContent([| 65uy; 0uy |]))
                Expect.stringContains (failedText binary) "binary data" "NUL-body detection"

                let html = new ByteArrayContent(Encoding.UTF8.GetBytes "<p>café</p>")
                html.Headers.ContentType <- Headers.MediaTypeHeaderValue.Parse """text/html; charset="" """
                let! decoded = fetch html
                Expect.stringEnds (returnedText decoded) "café" "quoted empty charset uses UTF-8"

                let! text = fetch (new StringContent(String('a', 1_501)))
                let body = (returnedText text).Split("\n\n", 2)[1]
                Expect.equal body.Length 1_000 "requested character bound"
                Expect.stringEnds body "[Content truncated.]" "explicit truncation note"
            }

        testCase "HTML converter prefers substantive main content and renders safe Markdown"
        <| fun () ->
            let html =
                "<!doctype html><!-- hidden --><html><head><title>title</title></head><body><nav>menu</nav><p>outside</p><main>"
                + "<h1>Heading</h1><p>"
                + String.replicate 30 "content "
                + """<a href="../page?q=1">link</a> <a href="jav&#97;script:evil()">safe label</a> &amp; <b>bold</b>
                   <pre><code>&lt;code&gt;</code></pre><table><tr><th>A</th><th>B</th></tr><tr><td>1</td><td>2</td></tr></table>
                   <script>if (a < b) contentHidden()</script><footer>footer</footer></main></body></html>"""

            let markdown = HtmlToMarkdown.convert (Uri "https://example.com/docs/index") html

            for part in
                [
                    "# Heading"
                    "[link](<https://example.com/page?q=1>)"
                    "safe label"
                    "**bold**"
                    "```\n<code>\n```"
                    "| A | B |\n| --- | --- |\n| 1 | 2 |"
                ] do
                Expect.stringContains markdown part "rendered Markdown"

            for hidden in [ "title"; "menu"; "outside"; "javascript"; "contentHidden"; "footer" ] do
                Expect.isFalse (markdown.Contains(hidden, StringComparison.Ordinal)) hidden

            let fallback =
                HtmlToMarkdown.convert (Uri "https://example.com/") "<body><p>also shown</p><main>brief</main></body>"

            Expect.stringContains fallback "also shown" "short main falls back to body"

        testCase "HTML DOM lists keep paragraphs inline and indent nested items"
        <| fun () ->
            let convert = HtmlToMarkdown.convert (Uri "https://example.com/")
            Expect.equal (convert "<ul><li><p>one</p></li></ul>") "- one" "paragraph starts after marker"

            Expect.equal
                (convert "<ul><li></li><li><p>two</p><p>three</p></li></ul>")
                "- \n- two\n    three"
                "empty items and continuation paragraphs preserve list structure"

            Expect.equal
                (convert "<ul><li><p>one</p><ul><li><p>two</p></li></ul></li><li>three</li></ul>")
                "- one\n    - two\n- three"
                "nested indentation"

        testCase "HTML literal elements preserve tags and decode entities once"
        <| fun () ->
            let convert = HtmlToMarkdown.convert (Uri "https://example.com/")

            Expect.equal
                (convert "<textarea>alpha <b>beta</b></textarea>")
                "alpha \\<b\\>beta\\</b\\>"
                "literal tags stay prose"

            Expect.equal (convert "<p>&amp;lt;b&amp;gt;</p>") "\\&lt;b\\&gt;" "entities are decoded once"

            Expect.equal
                (convert "<head><title><b>hidden</b></title><p>shown</p>")
                "shown"
                "native omitted head closure"

        testCase "HTML content-root discovery bounds deeply nested wrappers and short articles"
        <| fun () ->
            let html =
                "<body>"
                + String.replicate 2_000 "<div>"
                + String.replicate 20_000 "<article>brief</article>"
                + String.replicate 2_000 "</div>"
                + "</body>"

            let markdown, visits =
                HtmlToMarkdown.convertWithVisits (Uri "https://example.com/") html

            Expect.stringEnds markdown "[Content truncated.]" "depth exhaustion is reported"
            Expect.isLessThanOrEqual visits 100_000 "total DOM visits stay within the visit budget"
            Expect.isLessThanOrEqual visits 600 "discovery and fallback stop at the depth limit"

        for count, fragment, label in
            [
                25_000, "<article>brief</article>", "short articles"
                50_000, "<span>x</span>", "spans"
            ] do
            testCase $"HTML fallback preserves opening prose after discovery exhausts its budget ({label})"
            <| fun () ->
                let html =
                    "<body><p>Useful opening text</p>" + String.replicate count fragment + "</body>"

                let markdown, visits =
                    HtmlToMarkdown.convertWithVisits (Uri "https://example.com/") html

                Expect.stringContains markdown "Useful opening text" "fallback retains opening prose"
                Expect.stringEnds markdown "[Content truncated.]" "visit exhaustion is reported"
                Expect.isLessThanOrEqual visits 100_000 "total DOM visits stay within the visit budget"

        testCase "HTML DOM traversal and code output truncate within the character budget"
        <| fun () ->
            for html in
                [
                    "<p>" + String.replicate 100_010 "a" + "</p>"
                    "<pre>" + String.replicate 100_010 "a" + "</pre>"
                    String.replicate 100_010 "<span>x</span>"
                ] do
                let markdown = HtmlToMarkdown.convert (Uri "https://example.com/") html
                Expect.isLessThanOrEqual markdown.Length 100_000 "hard output bound"
                Expect.stringEnds markdown "[Content truncated.]" "explicit truncation"

        testCase "HTML optional head closure preserves body prose without excess escaping"
        <| fun () ->
            let convert = HtmlToMarkdown.convert (Uri "https://example.com/")

            for body in
                [
                    "<body><p>one_two and C# are prose</p>"
                    "<p>one_two and C# are prose</p>"
                    "<main><p>one_two and C# are prose</p></main>"
                ] do
                Expect.equal
                    (convert ("<html><head><title>Hidden</title><meta charset='utf-8'>" + body))
                    "one_two and C# are prose"
                    "optional head closure"

            Expect.equal
                (convert "<blockquote># Literal</blockquote>")
                "> \\# Literal"
                "quote prefixes preserve literal heading text"

            Expect.equal
                (convert "<ul><li># Literal</li></ul>")
                "- \\# Literal"
                "list prefixes preserve literal heading text"

            Expect.equal
                (convert "<p># Heading</p><p>*literal* _word_ [link]</p>")
                "\\# Heading\n\n\\*literal\\* \\_word\\_ \\[link\\]"
                "Markdown syntax remains literal"

        testCase "wrapped socket and aggregate MCP failures retire dead connections"
        <| fun () ->
            let socket = SocketException(int SocketError.ConnectionReset)

            let wrapped =
                ModelContextProtocol.McpException("outer", InvalidOperationException("middle", socket))

            Expect.isTrue (McpToolAdapters.isConnectionFailure wrapped) "full inner chain"

            Expect.isTrue
                (McpToolAdapters.isConnectionFailure (AggregateException(InvalidOperationException "first", wrapped)))
                "all aggregate branches"

            Expect.isFalse
                (McpToolAdapters.isConnectionFailure (ModelContextProtocol.McpException "tool refused"))
                "ordinary tool refusal is not a disconnect"

        testCase "HTML formatting recovers after discarded and self-closing containers"
        <| fun () ->
            let convert = HtmlToMarkdown.convert (Uri "https://example.com/")

            for html in
                [
                    "<head><noscript><link></head><body>ok</body>"
                    "<script>ignored</script/>ok"
                    "<script>ignored</script ' >ok"
                ] do
                Expect.equal (convert html) "ok" html

            Expect.equal (convert "<script/>ok") "" "non-void script stays open and consumes the remaining text"
            Expect.equal (convert "<svg/>ok") "ok" "foreign SVG self-closes and leaves following prose visible"

            for name, expected in
                [
                    "pre", "```\nok\n```"
                    "code", "`ok`"
                    "a href='/docs'", "[ok](<https://example.com/docs>)"
                    "main", "ok"
                    "article", "ok"
                    "strong", "**ok**"
                    "b", "**ok**"
                    "em", "*ok*"
                    "i", "*ok*"
                    "blockquote", "> ok"
                    "ul", "ok"
                    "ol", "ok"
                    "table", "ok"
                    "td", "ok"
                    "th", "ok"
                    "h1", "# ok"
                    "h2", "## ok"
                    "h3", "### ok"
                    "h4", "#### ok"
                    "h5", "##### ok"
                    "h6", "###### ok"
                    "li", "- ok"
                    "tr", "ok"
                ] do
                Expect.equal (convert ("<" + name + "/>ok")) expected (name + " follows HTML5 tree construction")

            let prose = String.replicate 45 "inside "
            let preferred = convert ("<main/>outside<article>" + prose + "</article>")
            Expect.equal preferred ("outside" + prose.Trim()) "non-void main stays open and contains the article"

            Expect.equal
                (convert ("<main></main>outside<article>" + prose + "</article>"))
                (prose.Trim())
                "explicitly closed main leaves the article eligible"

            Expect.stringContains
                (convert """<a href="/docs?tail=\">link</a>""")
                "[link](<https://example.com/docs?tail=%5C>)"
                "trailing backslash is escaped inside the link"

            Expect.stringContains (convert "one<br/>two<hr/>three") "one\ntwo" "void elements retain their formatting"
    ]

let tests =
    testList
        "tool adapters"
        [
            testList
                "unit"
                (propertyTests
                 @ atomicWriteTests
                 @ patchTests
                 @ readTests
                 @ targetTests
                 @ sandboxTests
                 @ pathPermissionTests
                 @ skillTests
                 @ optionalToolTests)
            testList "integration" (fifoTests @ patchFileTests @ [ shellBoundary ] @ shellTests @ mountPolicyTests)
            testList "fetch/integration" proxyTests
            testList "fetch/unit" webTests
        ]
