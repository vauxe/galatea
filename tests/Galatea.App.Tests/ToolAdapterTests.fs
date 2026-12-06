module Galatea.App.ToolAdapterTests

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
        tracker: FileTracker
        directory: string
        sessionDirectory: string
        output: unit -> string
    }

let private capabilities child access =
    {
        workspace = Workspace.Dir("/fixture", access)
        isChild = child
        mode = PermissionMode.Ask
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
                    workspace = Galatea.Agent.Workspace.Dir(Path.GetTempPath(), Galatea.Agent.WorkspaceAccess.ReadWrite)
                    profile = None
                    rawPrompt = false
                    tools = Set.empty
                    mode = PermissionMode.Auto
                }
            directory = Some directory
            sessionDirectory = sessionDirectory
            worktreeReads = fun _ -> Task.FromResult(Ok(None, []))
            reviewedPath = None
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
        tracker = FileTracker()
        directory = directory
        sessionDirectory = sessionDirectory
        output = fun () -> lock buffer (fun () -> buffer.ToString())
    }

let private scope (h: Harness) : ToolScope =
    {
        directory = Some h.directory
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

let private diffSaveTests =
    [
        for operation in [ "edit"; "write" ] do
            for error in
                [
                    IOException("disk unavailable") :> exn
                    UnauthorizedAccessException("diff access denied")
                ] do
                fileCase (operation + " succeeds when saving a large diff hits " + error.GetType().Name)
                <| fun h ->
                    task {
                        let path = Path.Combine(h.directory, "file.txt")
                        let replacement = String.replicate 800 "new line\n"
                        File.WriteAllText(path, "before\n")

                        let context =
                            { h.context with
                                save =
                                    fun name _ ->
                                        Expect.equal name "diff.patch" "full diff save"
                                        raise error
                            }

                        let adapter, arguments =
                            if operation = "edit" then
                                FileTools.edit h.tracker,
                                args (
                                    TestJson.objectValue
                                        [
                                            "path", box (path)
                                            "old_string", box ("before\n")
                                            "new_string", box (replacement)
                                        ]
                                )
                            else
                                FileTools.write h.tracker,
                                args (TestJson.objectValue [ "path", box (path); "content", box (replacement) ])

                        let! read =
                            run (Composition.readFile h.tracker) h (TestJson.objectValue [ "path", box (path) ])

                        returnedText read |> ignore
                        let! outcome = adapter.run context arguments CancellationToken.None |> outcomeOf
                        Expect.equal (File.ReadAllText path) replacement "workspace write committed"
                        Expect.stringContains (returnedText outcome) "Full diff could not be saved." "success note"

                        match outcome with
                        | Outcome.Returned parts ->
                            match
                                parts
                                |> List.tryPick (function
                                    | Part.Diff(preview, None) -> Some preview
                                    | _ -> None)
                            with
                            | Some preview ->
                                Expect.isLessThanOrEqual (Encoding.UTF8.GetByteCount preview) 4096 "bounded preview"
                                Expect.isTrue (preview.EndsWith '\n') "line-aligned preview"
                                Expect.stringContains preview "+new line" "preview retains edits"
                            | None -> failtest "the preview was omitted"
                        | other -> failtestf "expected successful file write, got %O" other
                    }
    ]

[<DllImport("libc")>]
extern uint32 private umask(uint32 mask)

let private atomicWriteTests =
    [
        testSequenced (
            fileCase "new workspace files honor umask and private files stay owner only" (fun h ->
                task {
                    let original = umask 0o022u

                    try
                        for mask, expected in [ 0o022u, 0o644; 0o077u, 0o600 ] do
                            umask mask |> ignore
                            let path = Path.Combine(h.directory, string mask)

                            let! result =
                                run
                                    (FileTools.write h.tracker)
                                    h
                                    (TestJson.objectValue [ "path", box (path); "content", box ("new") ])

                            returnedText result |> ignore
                            Expect.equal (int (File.GetUnixFileMode path)) expected "mode after publication"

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

                let! result =
                    run
                        (FileTools.write h.tracker)
                        h
                        (TestJson.objectValue [ "path", box (path); "content", box ("short") ])

                returnedText result |> ignore
                Expect.equal (File.ReadAllText path) "short" "small buffered replacement"
                Expect.equal (int (File.GetUnixFileMode path)) applied "full applied mode survived flush"
            }

        fileCase "workspace writes publish and track files in a search-write-only parent"
        <| fun h ->
            task {
                let directory =
                    Directory.CreateDirectory(Path.Combine(h.directory, "drop")).FullName

                let path = Path.Combine(directory, "target")
                File.SetUnixFileMode(directory, enum 0o300)

                try
                    for value in [ "first"; "second" ] do
                        let! result =
                            run
                                (FileTools.write h.tracker)
                                h
                                (TestJson.objectValue [ "path", box (path); "content", box (value) ])

                        returnedText result |> ignore
                        Expect.equal (File.ReadAllText path) value "published via search descriptor"

                    File.WriteAllText(path, "external")

                    Expect.isError
                        (h.tracker.WithWriteFile(h.context.session, path, false, fun _ _ _ bytes -> Ok bytes))
                        "recorded published bytes"
                finally
                    File.SetUnixFileMode(directory, enum 0o700)
            }

        fileCase "directory sync failure follows publication and the fingerprint commit"
        <| fun h ->
            task {
                let path = Path.Combine(h.directory, "synced")
                let bytes = Encoding.UTF8.GetBytes "new"
                File.WriteAllText(path, "old")
                h.tracker.PrepareRecord (h.context.session, path, Encoding.UTF8.GetBytes "old") ()
                let mutable inGate = false

                let sync _ =
                    Expect.isFalse inGate "directory sync is outside the host commit gate"
                    raise (IOException "directory sync failed")

                let commit publish =
                    inGate <- true

                    try
                        publish ()

                        Expect.equal
                            (h.tracker.WithWriteFile(h.context.session, path, false, fun _ _ _ bytes -> Ok bytes))
                            (Ok(Some bytes))
                            "fingerprint inside gate"
                    finally
                        inGate <- false

                let publication =
                    SafeFs.withFileParent path false (fun parent name ->
                        let entry = Galatea.UnixFileStatus.revisionAt parent name

                        let context =
                            { h.context with
                                commitObservation = commit
                            }

                        FileTools.writeAtomic
                            sync
                            context
                            h.tracker
                            path
                            parent
                            name
                            entry
                            (Some(Encoding.UTF8.GetBytes "old"))
                            bytes
                            CancellationToken.None)

                Expect.equal
                    publication
                    (Ok(WorkspacePublication.SyncFailed "directory sync failed"))
                    "the already committed write preserves its distinct outcome"

                Expect.equal (File.ReadAllBytes path) bytes "rename succeeded"

                Expect.equal
                    (h.tracker.WithWriteFile(h.context.session, path, false, fun _ _ _ bytes -> Ok bytes))
                    (Ok(Some bytes))
                    "new fingerprint"
            }

        fileCase "an external save before publication is preserved"
        <| fun h ->
            task {
                let path = Path.Combine(h.directory, "external.txt")
                File.WriteAllText(path, "initial text")
                h.tracker.PrepareRecord (h.context.session, path, Encoding.UTF8.GetBytes "initial text") ()

                let editorText = "external txt"

                let context =
                    { h.context with
                        commitObservation =
                            fun commit ->
                                File.WriteAllText(path, editorText)
                                File.SetLastWriteTimeUtc(path, DateTime.UnixEpoch)
                                commit ()
                    }

                let! result =
                    (FileTools.edit h.tracker).run
                        context
                        (args (
                            TestJson.objectValue
                                [
                                    "path", box "external.txt"
                                    "old_string", box "initial text"
                                    "new_string", box "replacement"
                                ]
                        ))
                        CancellationToken.None

                Expect.stringContains
                    (failedText result.outcome)
                    "changed before publication"
                    "reject stale prepared edit"

                Expect.equal (File.ReadAllText path) editorText "same-size external save remains intact"
            }

        fileCase "a replaced ancestor cannot redirect a prepared file or its cleanup"
        <| fun h ->
            task {
                for active in [ true; false ] do
                    let name = if active then "commit" else "discard"
                    let parent = Directory.CreateDirectory(Path.Combine(h.directory, name)).FullName
                    let pinned = parent + ".original"

                    let other =
                        Directory.CreateDirectory(Path.Combine(h.sessionDirectory, name)).FullName

                    let target = "target"
                    File.WriteAllText(Path.Combine(other, target), "untouched")

                    let onCommit commit =
                        Directory.Move(parent, pinned)
                        Directory.CreateSymbolicLink(parent, other) |> ignore

                        if active then
                            commit ()

                    let context =
                        { h.context with
                            commitObservation = onCommit
                        }

                    let! result =
                        (FileTools.write h.tracker).run
                            context
                            (args (
                                TestJson.objectValue
                                    [ "path", box (Path.Combine(parent, target)); "content", box ("prepared") ]
                            ))
                            CancellationToken.None

                    if active then
                        returnedText result.outcome |> ignore

                        Expect.equal
                            (File.ReadAllText(Path.Combine(pinned, target)))
                            "prepared"
                            "pinned directory receives replacement"
                    else
                        failedText result.outcome |> ignore
                        Expect.isEmpty (Directory.GetFiles pinned) "failed write removes the pinned temporary"

                    Expect.equal
                        (File.ReadAllText(Path.Combine(other, target)))
                        "untouched"
                        "replacement directory untouched"

                    Expect.throwsT<IOException>
                        (fun () -> SafeFs.withFileParent (Path.Combine(parent, "missing", target)) true (fun _ _ -> ()))
                        "no traversal through the new link"

                    Expect.isFalse (Directory.Exists(Path.Combine(other, "missing"))) "mkdir stayed confined"
            }

        fileCase "a replaced temporary inode is refused and cleanup preserves the external entry"
        <| fun h ->
            task {
                let swap publish =
                    let temporary = Directory.GetFiles(h.directory, "*.galatea.tmp") |> Array.exactlyOne
                    File.Delete temporary
                    File.WriteAllText(temporary, "substitute")
                    publish ()

                let context =
                    { h.context with
                        commitObservation = swap
                    }

                let attempt () =
                    task {
                        let! _ =
                            (FileTools.write h.tracker).run
                                context
                                (args (TestJson.objectValue [ "path", box ("target"); "content", box ("original") ]))
                                CancellationToken.None

                        ()
                    }

                do! Galatea.TestSupport.throwsTask<IOException> attempt "refuse changed temporary file"
                Expect.isFalse (File.Exists(Path.Combine(h.directory, "target"))) "target was never published"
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

                let context =
                    { h.context with
                        commitObservation = onCommit
                    }

                let attempt () =
                    task {
                        let! _ =
                            (FileTools.write h.tracker).run
                                context
                                (args (TestJson.objectValue [ "path", box (path); "content", box ("updated") ]))
                                CancellationToken.None

                        ()
                    }

                do! Galatea.TestSupport.throwsTask<IOException> attempt "late symlink refused"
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

        fileCase "atomic write prepares its temporary file before acquiring the commit gate"
        <| fun h ->
            task {
                File.WriteAllText(Path.Combine(h.directory, "a.txt"), String('x', 2_000_000))
                let mutable prepared = false

                let context =
                    { h.context with
                        commitObservation =
                            fun commit ->
                                let temporary = Directory.GetFiles(h.directory, "*.galatea.tmp") |> Array.exactlyOne

                                Expect.equal
                                    (File.ReadAllText temporary)
                                    "prepared"
                                    "the complete file exists before commit"

                                let allocated = GC.GetAllocatedBytesForCurrentThread()
                                commit ()

                                Expect.isLessThan
                                    (GC.GetAllocatedBytesForCurrentThread() - allocated)
                                    65536L
                                    "publication does not buffer source bytes under the commit gate"

                                prepared <- true
                    }

                let! result =
                    (FileTools.write h.tracker).run
                        context
                        (args (TestJson.objectValue [ "path", box ("a.txt"); "content", box ("prepared") ]))
                        CancellationToken.None

                returnedText result.outcome |> ignore
                Expect.isTrue prepared "commit was called"
                Expect.isEmpty (Directory.GetFiles(h.directory, "*.galatea.tmp")) "rename consumed the temporary file"
            }
        fileCase "an inactive atomic write discards its prepared temporary file"
        <| fun h ->
            task {
                let context =
                    { h.context with
                        commitObservation = ignore
                    }

                let! result =
                    (FileTools.write h.tracker).run
                        context
                        (args (TestJson.objectValue [ "path", box ("a.txt"); "content", box ("discard") ]))
                        CancellationToken.None

                Expect.stringContains (failedText result.outcome) "no longer active" "inactive turn is refused"
                Expect.isEmpty (Directory.GetFiles h.directory) "neither destination nor temporary file survives"
            }
    ]

let private readTests =
    [
        fileCase "read numbers lines and honors offset and limit"
        <| fun h ->
            task {
                File.WriteAllText(Path.Combine(h.directory, "a.txt"), "one\ntwo\nthree\nfour\n")

                let! all =
                    run (Composition.readFile h.tracker) h (TestJson.objectValue [ "path", box ("a.txt") ])

                Expect.equal (returnedText all) "     1\tone\n     2\ttwo\n     3\tthree\n     4\tfour\n" "all lines"

                let! window =
                    run
                        (Composition.readFile h.tracker)
                        h
                        (TestJson.objectValue [ "path", box ("a.txt"); "offset", box (2); "limit", box (2) ])

                Expect.equal
                    (returnedText window)
                    "     2\ttwo\n     3\tthree\n(More lines follow. Continue with offset 4.)\n"
                    "a window names the next offset"

                let! past =
                    run
                        (Composition.readFile h.tracker)
                        h
                        (TestJson.objectValue [ "path", box ("a.txt"); "offset", box (9) ])

                Expect.stringContains (failedText past) "past the end" "an offset past the end is refused"
            }

        fileCase "a large explicit read window stops at its encoded page budget"
        <| fun h ->
            task {
                let path = Path.Combine(h.directory, "large.txt")
                File.WriteAllText(path, String('\n', 2_000_000))

                let read offset =
                    run
                        (Composition.readFile h.tracker)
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

        fileCase "text read preserves UTF-8 and the fingerprint across the sample boundary"
        <| fun h ->
            task {
                let path = Path.Combine(h.directory, "sample.txt")
                let bytes = Encoding.UTF8.GetBytes(String('a', 8190) + "\n界end")
                File.WriteAllBytes(path, bytes)

                let! window =
                    run
                        (Composition.readFile h.tracker)
                        h
                        (TestJson.objectValue [ "path", box ("sample.txt"); "offset", box (2) ])

                Expect.equal (returnedText window) "     2\t界end\n" "the sampled byte and remaining UTF-8 bytes join"

                Expect.equal
                    (h.tracker.WithWriteFile(h.context.session, path, false, fun _ _ _ bytes -> Ok bytes))
                    (Ok(Some bytes))
                    "full content observed"
            }

        fileCase "read resolves Session files under the Session directory"
        <| fun h ->
            task {
                Directory.CreateDirectory(Path.Combine(h.sessionDirectory, "tasks")) |> ignore
                File.WriteAllText(Path.Combine(h.sessionDirectory, "tasks", "t1.out"), "task output\n")

                let! outcome =
                    run (Composition.readFile h.tracker) h (TestJson.objectValue [ "path", box ("tasks/t1.out") ])

                Expect.equal (returnedText outcome) "     1\ttask output\n" "the task output file is read"

                let! missing =
                    run (Composition.readFile h.tracker) h (TestJson.objectValue [ "path", box ("tasks/none.out") ])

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
                        workspace = Galatea.Agent.Workspace.Dir(h.directory, Galatea.Agent.WorkspaceAccess.ReadWrite)
                        profile = None
                        rawPrompt = false
                        tools = Set.empty
                        mode = PermissionMode.Ask
                    }

                let! unconfigured =
                    (services.model ModelThinking.Configured settings).stream
                        {
                            settings = settings
                            instructions = ""
                            tools = []
                            messages = []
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

        fileCase "read and edit reject invalid UTF-8 beyond the requested window"
        <| fun h ->
            task {
                let path = Path.Combine(h.directory, "text.txt")
                let bytes = Array.concat [ "first\n"B; Array.create 8192 (byte 'x'); [| 0xffuy |] ]
                File.WriteAllBytes(path, bytes)

                let! reading =
                    run
                        (Composition.readFile h.tracker)
                        h
                        (TestJson.objectValue [ "path", box (path); "limit", box (1) ])

                Expect.stringContains (failedText reading) "not UTF-8 text" "read validates the entire input"

                let! editing =
                    run
                        (FileTools.edit h.tracker)
                        h
                        (TestJson.objectValue
                            [
                                "path", box (path)
                                "old_string", box ("first")
                                "new_string", box ("second")
                            ])

                Expect.stringContains (failedText editing) "not UTF-8 text" "edit uses the same validation"
                Expect.equal (File.ReadAllBytes path) bytes "invalid bytes survive refusal"
            }

        fileCase "read refuses directories, missing files, and binary files"
        <| fun h ->
            task {
                File.WriteAllBytes(Path.Combine(h.directory, "blob.bin"), [| 1uy; 0uy; 2uy |])

                let! directory =
                    run (Composition.readFile h.tracker) h (TestJson.objectValue [ "path", box (".") ])

                let! missing =
                    run (Composition.readFile h.tracker) h (TestJson.objectValue [ "path", box ("none.txt") ])

                let! binary =
                    run (Composition.readFile h.tracker) h (TestJson.objectValue [ "path", box ("blob.bin") ])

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
        fileCase "read and edit promptly refuse a FIFO without a writer"
        <| fun h ->
            task {
                if not (OperatingSystem.IsLinux()) then
                    skiptest "This FIFO fixture uses Linux."

                let path = Path.Combine(h.directory, "pipe")
                Expect.equal (Fifo.create (path, 0o600u)) 0 "FIFO created"

                let! reading =
                    Task
                        .Run<Outcome>(fun () ->
                            run (Composition.readFile h.tracker) h (TestJson.objectValue [ "path", box (path) ]))
                        .WaitAsync(TimeSpan.FromSeconds 2.)

                Expect.stringContains (failedText reading) "seekable" "read refuses nonseekable input"

                let! editing =
                    Task
                        .Run<Outcome>(fun () ->
                            run
                                (FileTools.edit h.tracker)
                                h
                                (TestJson.objectValue
                                    [ "path", box (path); "old_string", box ("a"); "new_string", box ("b") ]))
                        .WaitAsync(TimeSpan.FromSeconds 2.)

                Expect.stringContains (failedText editing) "seekable" "edit refuses nonseekable input"
            }
    ]

let private editTests =
    [
        fileCase "edit replaces a unique occurrence and preserves the rest"
        <| fun h ->
            task {
                let path = Path.Combine(h.directory, "code.txt")
                File.WriteAllText(path, "let a = 1\nlet b = 2\n")

                let! outcome =
                    run
                        (FileTools.edit h.tracker)
                        h
                        (JsonElement.Parse """{"path":"code.txt","old_string":"b = 2","new_string":"b = 3"}""")

                Expect.stringContains (returnedText outcome) "replaced 1 occurrence" "one replacement"
                Expect.equal (File.ReadAllText path) "let a = 1\nlet b = 3\n" "the file changed exactly"
            }

        fileCase "edit refuses missing and ambiguous text unless replace_all"
        <| fun h ->
            task {
                let path = Path.Combine(h.directory, "code.txt")
                File.WriteAllText(path, "x x x")

                let! missing =
                    run
                        (FileTools.edit h.tracker)
                        h
                        (TestJson.objectValue
                            [ "path", box ("code.txt"); "old_string", box ("y"); "new_string", box ("z") ])

                let! ambiguous =
                    run
                        (FileTools.edit h.tracker)
                        h
                        (TestJson.objectValue
                            [ "path", box ("code.txt"); "old_string", box ("x"); "new_string", box ("z") ])

                Expect.stringContains (failedText missing) "not found" "absent text is refused"
                Expect.stringContains (failedText ambiguous) "occurs 3 times" "ambiguous text is refused"
                Expect.equal (File.ReadAllText path) "x x x" "refusals leave the file unchanged"

                let! all =
                    run
                        (FileTools.edit h.tracker)
                        h
                        (JsonElement.Parse
                            """{"path":"code.txt","old_string":"x","new_string":"z","replace_all":true}""")

                Expect.stringContains (returnedText all) "replaced 3 occurrences" "every occurrence is replaced"
                Expect.equal (File.ReadAllText path) "z z z" "replace_all edits every occurrence"
            }

        fileCase "replace_all refuses expansion beyond 20 MiB before writing"
        <| fun h ->
            task {
                let path = Path.Combine(h.directory, "expansion.txt")
                let original = String('x', 32 * 1024)
                File.WriteAllText(path, original)

                let! outcome =
                    run
                        (FileTools.edit h.tracker)
                        h
                        (TestJson.objectValue
                            [
                                "path", box (path)
                                "old_string", box ("x")
                                "new_string", box (String('y', 1024))
                                "replace_all", box (true)
                            ])

                Expect.stringContains (failedText outcome) "20 MiB" "expansion refuses through the tool result"
                Expect.equal (File.ReadAllText path) original "refusal never writes the expanded file"
            }

        fileCase "edit refuses an oversized file before decoding it"
        <| fun h ->
            task {
                let path = Path.Combine(h.directory, "large.txt")
                let length = 20L * 1024L * 1024L + 1L

                do
                    use file = File.Create path
                    file.SetLength length

                let! editing =
                    run
                        (FileTools.edit h.tracker)
                        h
                        (TestJson.objectValue [ "path", box (path); "old_string", box ("a"); "new_string", box ("b") ])

                Expect.stringContains (failedText editing) "exceeds the configured limit" "edit is bounded"
                Expect.equal (FileInfo(path).Length) length "the refusal leaves the file intact"
            }

        fileCase "atomic edit and write preserve executable permissions and remove their temporary files"
        <| fun h ->
            task {
                let path = Path.Combine(h.directory, "script.sh")
                let mode = enum<UnixFileMode> 0o755
                File.WriteAllText(path, "#!/bin/sh\necho before\n")

                if not (OperatingSystem.IsWindows()) then
                    File.SetUnixFileMode(path, mode)

                let verify text =
                    Expect.equal (File.ReadAllText path) text "complete replacement"
                    Expect.isEmpty (Directory.GetFiles(h.directory, "*.galatea.tmp")) "no temporary files"

                    if not (OperatingSystem.IsWindows()) then
                        Expect.equal (File.GetUnixFileMode path) mode "executable mode is retained"

                let! edited =
                    run
                        (FileTools.edit h.tracker)
                        h
                        (TestJson.objectValue
                            [
                                "path", box (path)
                                "old_string", box ("before")
                                "new_string", box ("edited")
                            ])

                returnedText edited |> ignore
                verify "#!/bin/sh\necho edited\n"

                let! written =
                    run
                        (FileTools.write h.tracker)
                        h
                        (TestJson.objectValue [ "path", box (path); "content", box ("#!/bin/sh\necho written\n") ])

                returnedText written |> ignore
                verify "#!/bin/sh\necho written\n"
            }

        fileCase "write creates parent directories and overwrites"
        <| fun h ->
            task {
                let! created =
                    run
                        (FileTools.write h.tracker)
                        h
                        (TestJson.objectValue [ "path", box ("nested/dir/new.txt"); "content", box ("first") ])

                let path = Path.Combine(h.directory, "nested", "dir", "new.txt")
                Expect.stringContains (returnedText created) "Created" "a new file is created"
                Expect.equal (File.ReadAllText path) "first" "the content is written"

                let! replaced =
                    run
                        (FileTools.write h.tracker)
                        h
                        (TestJson.objectValue [ "path", box (path); "content", box ("second") ])

                Expect.stringContains (returnedText replaced) "Overwrote" "an existing file is overwritten"
                Expect.equal (File.ReadAllText path) "second" "the new content replaces the old"
            }
    ]

let private fileTrackingTests =
    let pathOf (h: Harness) =
        Path.Combine(h.directory, "tracked.txt")

    let read h =
        run (Composition.readFile h.tracker) h (TestJson.objectValue [ "path", box (pathOf h) ])

    let write h text =
        run (FileTools.write h.tracker) h (TestJson.objectValue [ "path", box (pathOf h); "content", box (text) ])

    let edit h oldText newText =
        run
            (FileTools.edit h.tracker)
            h
            (TestJson.objectValue
                [
                    "path", box (pathOf h)
                    "old_string", box (oldText)
                    "new_string", box (newText)
                ])

    let otherSession (h: Harness) =
        { h with
            context =
                { h.context with
                    session = SessionId "other"
                }
        }

    let observed h =
        task {
            let! result = read h
            returnedText result |> ignore
        }

    let expectChanged outcome =
        Expect.stringContains
            (failedText outcome)
            "modified externally or by another Session"
            "the result explains why the Session must read again"

    [
        for maximumSessions, maximumPaths, label in [ 2, 1, "path"; 1, 2, "Session" ] do
            fileCase $"a queued write keeps its fingerprint through {label} eviction"
            <| fun original ->
                task {
                    let tracker = FileTracker(maximumSessions, maximumPaths)
                    let h = { original with tracker = tracker }
                    let path = pathOf h

                    let entered =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    use release = new ManualResetEventSlim()
                    let timeout = TimeSpan.FromSeconds 8.
                    File.WriteAllText(path, "original")
                    do! observed h

                    let holder =
                        Task.Run<unit>(fun () ->
                            tracker.WithPathLock(
                                (otherSession h).context.session,
                                path,
                                fun () ->
                                    entered.SetResult()
                                    Expect.isTrue (release.Wait timeout) "the write holder was released"
                            ))

                    let! queued =
                        task {
                            try
                                do! entered.Task.WaitAsync timeout
                                let queued = write h "unexpected replacement"
                                Expect.isFalse queued.IsCompleted "the write is queued behind the existing holder"
                                let otherPath = Path.Combine(h.directory, "other.txt")
                                let otherTracker = if maximumPaths = 1 then h else otherSession h
                                tracker.PrepareRecord (otherTracker.context.session, otherPath, [| 0uy |]) ()
                                File.WriteAllText(path, "external replacement")
                                return queued
                            finally
                                release.Set()
                        }

                    do! holder.WaitAsync timeout
                    let! outcome = queued.WaitAsync timeout
                    expectChanged outcome

                    Expect.equal
                        (File.ReadAllText path)
                        "external replacement"
                        "the queued writer refused stale content"
                }

        fileCase "edit and write detect an external replacement with the same size and timestamp"
        <| fun h ->
            task {
                let path = pathOf h
                File.WriteAllText(path, "keep a")
                let timestamp = File.GetLastWriteTimeUtc path
                do! observed h
                File.WriteAllText(path, "keep b")
                File.SetLastWriteTimeUtc(path, timestamp)

                let! edited = edit h "keep" "lose"
                expectChanged edited
                let! written = write h "replacement"
                expectChanged written
                Expect.equal (File.ReadAllText path) "keep b" "the external contents survive"
            }

        fileCase "write refuses to recreate a tracked file deleted externally"
        <| fun h ->
            task {
                let path = pathOf h
                File.WriteAllText(path, "original")
                do! observed h
                File.Delete path
                let! outcome = write h "replacement"
                Expect.stringContains (failedText outcome) "deleted on disk" "the missing file is reported"
                Expect.isFalse (File.Exists path) "the file stays deleted"
            }

        fileCase "first writes and edits can modify files a Session never observed"
        <| fun h ->
            task {
                let path = pathOf h
                File.WriteAllText(path, "original")
                let! overwritten = write h "written"
                returnedText overwritten |> ignore
                let other = otherSession h
                let! edited = edit other "written" "edited"
                returnedText edited |> ignore
                Expect.equal (File.ReadAllText path) "edited" "both first modifications succeed"

                File.Delete path

                let fresh =
                    { h with
                        context =
                            { h.context with
                                session = SessionId "fresh"
                            }
                    }

                let! created = write fresh "created"
                returnedText created |> ignore
                Expect.equal (File.ReadAllText path) "created" "an unobserved path can be created"
            }

        fileCase "own edits refresh the fingerprint and a metadata-only touch is accepted"
        <| fun h ->
            task {
                let path = pathOf h
                File.WriteAllText(path, "first")
                do! observed h
                let! first = edit h "first" "second"
                returnedText first |> ignore
                File.SetLastWriteTimeUtc(path, DateTime.UnixEpoch)
                let! second = edit h "second" "third"
                returnedText second |> ignore
                Expect.equal (File.ReadAllText path) "third" "both edits take effect"
            }

        fileCase "an edit by another Session is visible to the first Session's fingerprint check"
        <| fun h ->
            task {
                let path = pathOf h
                File.WriteAllText(path, "keep first")
                do! observed h
                let! other = edit (otherSession h) "first" "second"
                returnedText other |> ignore
                let! stale = edit h "keep" "lose"
                expectChanged stale
                Expect.equal (File.ReadAllText path) "keep second" "only the other Session's edit takes effect"
            }

        fileCase "rereading refreshes the fingerprint after an external change"
        <| fun h ->
            task {
                let path = pathOf h
                File.WriteAllText(path, "first")
                do! observed h
                File.WriteAllText(path, "external")
                do! observed h
                let! result = edit h "external" "edited"
                returnedText result |> ignore
                Expect.equal (File.ReadAllText path) "edited" "the newer observation allows the edit"
            }

        fileCase "the observation limit evicts the oldest path without clearing another Session"
        <| fun h ->
            task {
                let path = pathOf h
                File.WriteAllText(path, "before")
                do! observed h
                let other = otherSession h
                do! observed other

                for number in 1..256 do
                    h.tracker.PrepareRecord (h.context.session, Path.Combine(h.directory, string number), [| 1uy |]) ()

                File.WriteAllText(path, "after")

                let check session =
                    h.tracker.WithWriteFile(session, path, false, fun _ _ _ verified -> Ok verified)

                Expect.equal (check h.context.session) (Ok None) "the oldest path was evicted"
                Expect.isError (check other.context.session) "the other Session still detects the external edit"
            }

        fileCase "clearing one Session discards only its fingerprints"
        <| fun h ->
            task {
                let path = pathOf h
                File.WriteAllText(path, "first")
                do! observed h
                let other = otherSession h
                do! observed other
                File.WriteAllText(path, "external")
                h.tracker.ClearSession h.context.session
                let! edited = edit h "external" "edited"
                returnedText edited |> ignore
                let! stale = write other "overwrite"
                expectChanged stale
                Expect.equal (File.ReadAllText path) "edited" "the other Session retains its fingerprint"
            }

        fileCase "parallel writes to the same observed file allow exactly one replacement"
        <| fun h ->
            task {
                let path = pathOf h
                File.WriteAllText(path, "first")
                do! observed h
                let other = otherSession h
                do! observed other

                let start =
                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                let replace session content =
                    task {
                        do! start.Task
                        return! write session content
                    }

                let writes = Task.WhenAll [ replace h "left"; replace other "right" ]
                start.SetResult()
                let! outcomes = writes

                match outcomes with
                | [| Outcome.Returned _; stale |] ->
                    expectChanged stale
                    Expect.equal (File.ReadAllText path) "left" "the first Session won"
                | [| stale; Outcome.Returned _ |] ->
                    expectChanged stale
                    Expect.equal (File.ReadAllText path) "right" "the second Session won"
                | _ -> failtestf "Expected exactly one successful write, got %O" outcomes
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
                    ((Composition.readFile h.tracker).target
                        s
                        (args (TestJson.objectValue [ "path", box ("src/a.fs") ])))
                    (Ok(Target.Path(Path.Combine(h.directory, "src", "a.fs"))))
                    "relative reads resolve in the working directory"

                Expect.equal
                    ((Composition.readFile h.tracker).target
                        s
                        (args (TestJson.objectValue [ "path", box ("results/r.txt") ])))
                    (Ok(Target.Path(Path.Combine(h.sessionDirectory, "results", "r.txt"))))
                    "Session files resolve in the Session directory"

                Expect.equal
                    ((FileTools.edit h.tracker).target
                        s
                        (args (JsonElement.Parse """{"path":"../outside.txt","old_string":"a","new_string":"b"}""")))
                    (Ok(Target.Path(Path.GetFullPath(Path.Combine(h.directory, "..", "outside.txt")))))
                    "edit targets are normalized"

                Expect.equal
                    ((FileTools.write h.tracker).target
                        s
                        (args (TestJson.objectValue [ "path", box ("tasks/t.out"); "content", box ("") ])))
                    (Ok(Target.Path(Path.Combine(h.directory, "tasks", "t.out"))))
                    "writes never resolve to Session files"

                Expect.equal
                    (ShellTool.target
                        true
                        (ShellAccess.Workspace NetworkAccess.Offline)
                        (args (TestJson.objectValue [ "command", box ("git status && ls") ])))
                    (Ok(Target.Command(CommandScope.OfflineSandbox, "git status && ls")))
                    "shell targets the command"

                Expect.isError
                    ((Composition.readFile h.tracker).target s """{"path":"a","extra":1}""")
                    "unknown arguments are refused"

                Expect.isError
                    (ShellTool.target
                        true
                        (ShellAccess.Workspace NetworkAccess.Offline)
                        (args (TestJson.objectValue [ "command", box ("ls"); "timeout_ms", box (0) ])))
                    "timeouts are positive"

                Expect.isError ((FileTools.edit h.tracker).target s "[]") "arguments must be an object"
            }
    ]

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

        testCase "bubblewrap mounts writable paths before nested read-only paths"
        <| fun () ->
            let policy =
                {
                    workdir = "/project space"
                    tempDirectory = "/scratch"
                    dataDirectory = "/project space/state"
                    worktreeRoot = None
                    allowedReadWorktrees = []
                    readOnlyPaths = [ "/project space/.git/hooks" ]
                    access = ShellAccess.Workspace NetworkAccess.Offline
                }

            Expect.equal
                (Sandbox.bubblewrapArguments policy [ "/bin/bash"; "-c"; "echo ok" ])
                [
                    "--ro-bind"
                    "/"
                    "/"
                    "--bind"
                    "/project space"
                    "/project space"
                    "--bind"
                    "/scratch"
                    "/scratch"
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
                    "--ro-bind-try"
                    "/project space/.git/hooks"
                    "/project space/.git/hooks"
                    "--tmpfs"
                    "/project space/state"
                    "--remount-ro"
                    "/project space/state"
                    "--tmpfs"
                    "/run"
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
                {
                    workdir = "/project with \"quotes\" and \\slash"
                    tempDirectory = "/private/var/temp"
                    dataDirectory = "/project with \"quotes\" and \\slash/state"
                    worktreeRoot = None
                    allowedReadWorktrees = []
                    readOnlyPaths = [ "/project/.git/hooks" ]
                    access = ShellAccess.Workspace NetworkAccess.Offline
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
                    """(allow network-bind (local unix-socket (subpath "/private/var/temp")))"""
                    """(allow network-outbound (remote unix-socket (subpath "/private/var/temp")))"""
                    """(allow file-write* (subpath "/project with \"quotes\" and \\slash") (subpath "/private/var/temp") (literal "/dev/null"))"""
                    """(deny file-write* (subpath "/project/.git/hooks"))"""
                    """(deny file-read* file-write* (subpath "/project with \"quotes\" and \\slash/state"))"""
                    """(deny network-outbound (remote unix-socket (subpath "/project with \"quotes\" and \\slash/state")))"""
                ]
                |> String.concat "\n"

            Expect.equal (Sandbox.seatbeltProfile policy) expected "the full profile preserves rule order and escaping"

        testCase "read-only Seatbelt permits writes only to the null device"
        <| fun () ->
            let policy =
                {
                    workdir = "/project"
                    tempDirectory = "/scratch"
                    dataDirectory = "/project/state"
                    worktreeRoot = None
                    allowedReadWorktrees = []
                    readOnlyPaths = []
                    access = ShellAccess.ReadOnly
                }

            let rules = (Sandbox.seatbeltProfile policy).Split('\n')
            let writes = rules |> Array.filter (fun rule -> rule.Contains "file-write")

            Expect.sequenceEqual
                writes
                [
                    "(deny file-write*)"
                    """(allow file-write-data (literal "/dev/null"))"""
                    """(deny file-read* file-write* (subpath "/project/state"))"""
                ]
                "write exceptions follow the blanket deny and leave nested data protected"

        fileCase "Seatbelt masks a future worktree root before the first checkout"
        <| fun h ->
            task {
                let root = Path.Combine(h.directory, "trees")
                Expect.isFalse (Directory.Exists root) "root has not been acquired"

                let policy =
                    {
                        workdir = h.directory
                        tempDirectory = "/scratch"
                        dataDirectory = h.sessionDirectory
                        worktreeRoot = Some root
                        allowedReadWorktrees = []
                        readOnlyPaths = []
                        access = ShellAccess.Workspace NetworkAccess.Offline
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
                    {
                        workdir = own
                        tempDirectory = "/scratch"
                        dataDirectory = data
                        worktreeRoot = Some root
                        allowedReadWorktrees = [ own; peer ]
                        readOnlyPaths = []
                        access = ShellAccess.ReviewWorktree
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
                let maskData = rules |> Array.findIndex ((=) (deny data))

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
                    (set rules[mask + 1 .. maskData - 1])
                    (set grants)
                    "only ancestor metadata and authorized checkout reads"

                Expect.sequenceEqual rules[maskData..] [ deny data ] "nested data stays hidden"
            }

        fileCase "shell sandboxes hide the managed root and reopen just the owned and authorized worktrees"
        <| fun h ->
            task {
                let root = Directory.CreateDirectory(Path.Combine(h.directory, "trees")).FullName

                let own, peer, foreign =
                    Path.Combine(root, "own"), Path.Combine(root, "peer"), Path.Combine(root, "foreign")

                let git = Path.Combine(own, ".git")

                let policy =
                    {
                        workdir = own
                        worktreeRoot = Some root
                        allowedReadWorktrees = [ peer; own ]
                        access = ShellAccess.ChildWorkspace
                        readOnlyPaths = [ git ]
                        dataDirectory = h.sessionDirectory
                        tempDirectory = "/scratch"
                    }

                let args = Sandbox.bubblewrapArguments policy []

                let index xs =
                    args |> List.windowed (List.length xs) |> List.findIndex ((=) xs)

                let mask = index [ "--tmpfs"; root ]
                let ownMount = index [ "--bind"; own; own ]
                let peerMount = index [ "--ro-bind-try"; peer; peer ]
                Expect.isLessThan mask ownMount "hide root before binding owner"
                Expect.isLessThan mask peerMount "hide root before binding peer"
                Expect.isLessThan ownMount (index [ "--ro-bind-try"; git; git ]) "owner Git pointer read-only"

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

            let activation = Sandbox.requireLinux missing "/state"
            Expect.sequenceEqual tried [ "/usr/bin/bwrap"; "/bin/bwrap" ] "only trusted system locations"

            Expect.equal
                (Result.map ignore activation)
                (Error
                    "bubblewrap (bwrap) is required on Linux and WSL2. Install it (for example: sudo apt install bubblewrap) and restart Galatea.")
                "activation requires an install"

        fileCase "the sandbox resolves links in the workspace, temp, and protected paths"
        <| fun h ->
            task {
                let root = (Directory.GetParent h.directory |> nonNull).FullName

                let actualHooks =
                    Directory.CreateDirectory(Path.Combine(h.directory, "hooks-target")).FullName

                let git = Directory.CreateDirectory(Path.Combine(h.directory, ".git")).FullName
                let workLink = Path.Combine(root, "work-link")
                let tempLink = Path.Combine(root, "temp-link")
                let dataLink = Path.Combine(h.directory, "data-link")
                let state = Directory.CreateDirectory(Path.Combine(root, "state")).FullName

                Directory.CreateSymbolicLink(Path.Combine(git, "hooks"), "../hooks-target")
                |> ignore

                Directory.CreateSymbolicLink(workLink, "work") |> ignore
                Directory.CreateSymbolicLink(tempLink, "session") |> ignore
                Directory.CreateSymbolicLink(dataLink, "../state") |> ignore

                Expect.equal
                    (Sandbox.policy (ShellAccess.Workspace NetworkAccess.Offline) dataLink workLink tempLink (None, []))
                    (Ok
                        {
                            workdir = h.directory
                            tempDirectory = h.sessionDirectory
                            dataDirectory = state
                            worktreeRoot = None
                            allowedReadWorktrees = []
                            readOnlyPaths = [ actualHooks ]
                            access = ShellAccess.Workspace NetworkAccess.Offline
                        })
                    "links resolve before mounting writable or protected paths"
            }

        fileCase "a Session without a workspace cannot resolve file targets"
        <| fun h ->
            task {
                for path in [ "relative.txt"; Path.Combine(h.directory, "absolute.txt") ] do
                    Expect.isError (ToolPaths.resolve None path) "a file target requires a workspace"
            }
    ]

let private pathPermissionTests =
    [
        testCase "worktree overlap and Git metadata segments use the volume case policy"
        <| fun () ->
            let temp = Directory.CreateTempSubdirectory()

            try
                let root = Path.Combine(temp.FullName, "Tree")
                Directory.CreateDirectory root |> ignore
                let alias = Path.Combine(temp.FullName, "tree")
                let aliases = Directory.Exists alias
                Expect.equal (Galatea.HostPaths.within root (Path.Combine(alias, "sub"))) aliases "worktree prefix"
                Expect.isFalse (Galatea.HostPaths.within root (root + "s")) "directory boundary"
                Directory.CreateDirectory(Path.Combine(root, "sub", ".git")) |> ignore

                Expect.isFalse
                    (ToolPaths.outsideGitMetadata root (Path.Combine(root, "sub", ".git", "config")))
                    "exact metadata"

                Expect.equal
                    (ToolPaths.outsideGitMetadata root (Path.Combine(root, "sub", ".GIT", "config")))
                    (not aliases)
                    "nested metadata alias"

                Expect.isTrue
                    (ToolPaths.outsideGitMetadata root (Path.Combine(root, ".github", "config")))
                    "ordinary path"

                Expect.isFalse
                    (ToolPaths.outsideGitMetadata root (Path.Combine(root, "missing", ".GIT", "config")))
                    "unverified new metadata alias"
            finally
                temp.Delete true
        fileCase "read, edit and write resolve symlinks before deciding workspace permissions"
        <| fun h ->
            task {
                let root = (Directory.GetParent h.directory |> nonNull).FullName
                let outside = Path.Combine(root, "outside.txt")
                let link = Path.Combine(h.directory, "linked-file")
                let data = Path.Combine(h.directory, "state")
                File.WriteAllText(outside, "content")
                File.CreateSymbolicLink(link, "../outside.txt") |> ignore

                Directory.CreateSymbolicLink(Path.Combine(h.directory, "linked-dir"), "..")
                |> ignore

                let permissions =
                    {
                        worktreeRoot = None
                        directory = Some h.directory
                        sessionDirectory = h.sessionDirectory
                        readablePaths = []
                        home = root
                        protectedPaths = Sandbox.protectedPaths data h.directory |> requireOk "protected paths"
                    }

                let check mode (adapter: ToolAdapter) arguments path decision =
                    let target =
                        adapter.target (scope h) (args arguments) |> requireOk "permission target"

                    Expect.equal target (Target.Path path) "the permission target uses the resolved path"

                    Expect.equal
                        (Permissions.decide
                            mode
                            Permissions.empty
                            permissions
                            {
                                tool = adapter.spec.name
                                kind = adapter.kind
                                target = target
                            })
                        decision
                        adapter.spec.name

                let checkEdit path expected decision =
                    check
                        PermissionMode.Ask
                        (FileTools.edit h.tracker)
                        (TestJson.objectValue [ "path", box (path); "old_string", box ("a"); "new_string", box ("b") ])
                        expected
                        decision

                checkEdit "inside.txt" (Path.Combine(h.directory, "inside.txt")) Decision.Allow
                checkEdit "../outside.txt" outside Decision.Ask
                checkEdit "linked-file" outside Decision.Ask
                checkEdit ".git/hooks/pre-commit" (Path.Combine(h.directory, ".git/hooks/pre-commit")) Decision.Ask
                checkEdit "state/config.json" (Path.Combine(data, "config.json")) Decision.Ask

                check
                    PermissionMode.Ask
                    (FileTools.write h.tracker)
                    (TestJson.objectValue [ "path", box ("linked-dir/new/sub/file"); "content", box ("") ])
                    (Path.Combine(root, "new/sub/file"))
                    Decision.Ask

                check
                    PermissionMode.Ask
                    (Composition.readFile h.tracker)
                    (TestJson.objectValue [ "path", box ("linked-file") ])
                    outside
                    Decision.Ask
            }

        fileCase "a queued file write refuses a target changed by a symlink"
        <| fun h ->
            task {
                let root = (Directory.GetParent h.directory |> nonNull).FullName
                let outside = Path.Combine(root, "outside.txt")
                let destination = Path.Combine(h.directory, "destination.txt")
                File.WriteAllText(outside, "unchanged")

                let arguments =
                    args (TestJson.objectValue [ "path", box ("destination.txt"); "content", box ("updated") ])

                let target =
                    (FileTools.write h.tracker).target (scope h) arguments
                    |> requireOk "write target"

                Expect.equal target (Target.Path destination) "the new file was reviewed inside the workspace"

                File.CreateSymbolicLink(destination, outside) |> ignore

                let! outcome =
                    (FileTools.write h.tracker).run
                        { h.context with
                            reviewedPath = Some destination
                        }
                        arguments
                        CancellationToken.None

                Expect.stringContains
                    (failedText outcome.outcome)
                    "resolved path changed"
                    "a changed destination requires a new call"

                Expect.equal (File.ReadAllText outside) "unchanged" "the external file is untouched"
            }
    ]

let private skillTests =
    [
        fileCase "BOM Skills load and removed Skill files return the intended refusal"
        <| fun h ->
            task {
                let directory = Path.Combine(h.directory, "skills", "demo")
                Directory.CreateDirectory directory |> ignore
                let file = Path.Combine(directory, "SKILL.md")
                File.WriteAllText(file, "\uFEFF---\nname: demo\ndescription: A demo Skill.\n---\nInstructions.")

                let adapter, notices =
                    SkillTool.create [ Path.GetDirectoryName directory |> nonNull ] |> ok

                Expect.isEmpty notices "BOM is accepted"
                let adapter = adapter.Value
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

                match SkillTool.create [ skills ] with
                | Error reason -> failtestf "Skill activation failed: %s" reason
                | Ok(None, _) -> failtest "the Skill tool was not created"
                | Ok(Some adapter, notices) ->
                    Expect.isEmpty notices "no notices"
                    Expect.equal adapter.kind ToolKind.Harness "skill is a harness tool"

                    Expect.stringContains
                        adapter.spec.description
                        "demo: Demonstrates Skills."
                        "the catalog is described"

                    let! listed = run adapter h JsonFixture.empty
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
                    SkillTool.withGuide (fun _ -> None) (fun () -> (Ok profiles: Result<_, string>)) [] [ h.directory ]
                    |> requireOk "guide catalog"

                Expect.hasLength notices builtins.Length "one notice per reserved name"

                for name in builtins do
                    Expect.isTrue
                        (notices
                         |> List.exists (fun notice ->
                             notice.Contains("built-in Skill '" + name + "' takes precedence")))
                        name

                let! list = run adapter h JsonFixture.empty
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
                        tools = set [ "read"; "skill" ]
                        instructions = Some "private-instructions"
                    }

                let! next = load { h.context with settings = settings }
                let text = returnedText next

                for line in
                    [
                        "Available Profiles: editor"
                        "Enabled tools: read, skill"
                        "Model: next-model"
                        "Session storage directory: " + h.sessionDirectory
                    ] do
                    Expect.stringContains text line "the same adapter reflects current values"

                Expect.isFalse (text.Contains "private-instructions") "Session instructions stay private"
            }

        fileCase "no skill tool is created without installed Skills"
        <| fun h ->
            task {
                match SkillTool.create [ Path.Combine(h.directory, "none") ] with
                | Ok(None, []) -> ()
                | other -> failtestf "unexpected activation: %O" other
            }
    ]

let private mountPolicyTests =
    [
        fileCase "ToolSet continues after optional MCP failure and rejects required MCP failure"
        <| fun h ->
            task {
                let sandbox =
                    Sandbox.requireLinux Some h.sessionDirectory |> requireOk "workspace sandbox"

                let invalid =
                    {
                        prefix = "fixture"
                        required = false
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
                        skillDirectories = []
                    }

                let! optional = ToolSet.create options CancellationToken.None
                use available = optional |> Result.defaultWith failtest

                Expect.equal
                    (selected available false WorkspaceAccess.ReadWrite |> List.map _.spec.name)
                    [ "edit"; "read"; "shell"; "skill"; "web_fetch"; "write" ]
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

        fileCase "a tool set without optional tools has the file tools and sandboxed shell"
        <| fun h ->
            task {
                let sandbox =
                    Sandbox.requireLinux Some h.sessionDirectory |> requireOk "workspace sandbox"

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
                        skillDirectories = [ Path.Combine(h.directory, "skills") ]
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
                        [ "edit"; "read"; "shell"; "skill"; "web_fetch"; "write" ]
                        "required tools"

                    Expect.equal
                        (selected tools false WorkspaceAccess.ReadWrite |> List.map _.kind)
                        [
                            ToolKind.Edit
                            ToolKind.Read
                            ToolKind.Shell
                            ToolKind.Harness
                            ToolKind.ReadWithoutWorkspace
                            ToolKind.Edit
                        ]
                        "required tool kinds"

                    Expect.equal
                        (selected tools true WorkspaceAccess.ReadOnly |> List.map _.spec.name)
                        [ "read"; "shell"; "skill"; "web_fetch" ]
                        "read-only child tools include web fetch"

                    Expect.equal
                        (selected tools true WorkspaceAccess.ReadWrite |> List.map _.spec.name)
                        [ "edit"; "read"; "shell"; "skill"; "web_fetch"; "write" ]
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

            let previous =
                Environment.GetEnvironmentVariable allowed, Environment.GetEnvironmentVariable hidden

            let value = "fixture value with quotes ' \" and newline\nlast"
            let prefix = """test -z "${GALATEA_SHELL_TEST_HIDDEN+x}" && """
            let absent = prefix + """test -z "${GALATEA_SHELL_TEST_ALLOWED+x}" """

            try
                Environment.SetEnvironmentVariable(allowed, value)
                Environment.SetEnvironmentVariable(hidden, "filtered")
                let! before = run shell h (TestJson.objectValue [ "command", box (absent) ])
                Expect.stringContains (returnedText before) "Exit code: 0" "credentials are stripped by default"

                let initial =
                    configuration.Get(None, services.tools.loadedMcp ()) |> requireOk "settings"

                configuration.Update(
                    initial.version,
                    [
                        Galatea.Protocol.ConfigurationSection.Shell(Some { pass_env = Some [ allowed ] })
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
                            [ "command", box (prefix + """printf '%s\n' "$GALATEA_SHELL_TEST_ALLOWED" """) ])

                Expect.equal
                    (returnedText after)
                    (value + "\nExit code: 0")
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
                Environment.SetEnvironmentVariable(allowed, fst previous)
                Environment.SetEnvironmentVariable(hidden, snd previous)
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

                use runner =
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
                        (fun _ -> true),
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
                            true),
                        (fun _ release ->
                            release ()
                            Report.None),
                        ignore
                    )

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
                                Sandbox.requireLinux HostFilePath.trustedLinuxExecutable h.sessionDirectory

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

                let! passed = run (HookRunner.decorate feedback adapter) h host

                Expect.equal
                    passed
                    (Outcome.Returned
                        [
                            Part.Text "host sentinel\nExit code: 0"
                            Part.Text "\n[Hook feedback]\ninspected"
                        ])
                    "host output and post hook"

                let guarded =
                    HookRunner.decorate
                        { feedback with
                            preToolUse = [ hook "echo blocked; exit 2" ]
                        }
                        adapter

                let! denied =
                    run guarded h (TestJson.overlay host [ "command", box ("touch denied") ])

                Expect.equal denied (Outcome.Denied "blocked") "pre hook denied"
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
                    let outside = Path.Combine(root, "outside.txt")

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

                        Expect.equal shell.kind ToolKind.Shell "shell is always sandboxed"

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

                        Expect.isFalse
                            (Directory.Exists(tempPath.Substring 5))
                            "the private temporary directory is released"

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
        testCase "replace_all replaces every occurrence and a unique replace needs exactly one"
        <| fun () ->
            Check.One(
                config,
                Prop.forAll replaceCase (fun (source, oldText, newText) ->
                    let parts = source.Split(oldText, StringSplitOptions.None)
                    let count = parts.Length - 1
                    let edited = String.Join(newText, parts)

                    let all =
                        if count = 0 then
                            Error EditRefusal.NotFound
                        else
                            Ok(edited, count)

                    let unique =
                        match count with
                        | 0 -> Error EditRefusal.NotFound
                        | 1 -> Ok(edited, 1)
                        | _ -> Error(EditRefusal.Ambiguous count)

                    Expect.equal
                        (FileText.replace FileTracker.maximumTextBytes source oldText newText Occurrences.All)
                        all
                        "replace_all returns the reference output and count, or refuses a missing needle"

                    Expect.equal
                        (FileText.replace FileTracker.maximumTextBytes source oldText newText Occurrences.Unique)
                        unique
                        "unique replace returns the reference output and count, or refuses a missing or ambiguous needle")
            )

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
            let sandbox = Sandbox.requireLinux Some (Path.GetTempPath()) |> requireOk "sandbox"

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

            let sandbox = Sandbox.requireLinux Some (Path.GetTempPath()) |> requireOk "fixture"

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
                        (Ok(Target.Command(CommandScope.Unsandboxed, "pwd")))
                        "host target"

                    Expect.equal (adapter.inlineWait input) ToolInlineWait.Background "background host command"
                else
                    Expect.equal
                        (ShellTool.target false access input)
                        (Error "Unsandboxed commands are disabled by permissions.allow_unsandboxed.")
                        "host policy disabled"

                    Expect.equal
                        (ShellTool.target false access """{"command":"pwd","unsandboxed":false}""")
                        (Ok(Target.Command(CommandScope.OfflineSandbox, "pwd")))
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

                Expect.equal
                    (HostFilePath.trustedLinuxExecutable candidate)
                    (Some "/usr/bin/true")
                    "resolved system target"

                File.Delete candidate
                let parent = Directory.CreateDirectory(Path.Combine(directory, "writable")).FullName
                let target = Path.Combine(parent, "launcher")
                File.WriteAllText(target, "")
                File.CreateSymbolicLink(candidate, target) |> ignore
                File.SetUnixFileMode(parent, enum 0o777)
                File.SetUnixFileMode(target, enum 0o755)
                Expect.isNone (HostFilePath.trustedLinuxExecutable candidate) "world-writable resolved parent"
                File.SetUnixFileMode(parent, enum 0o770)
                Expect.isNone (HostFilePath.trustedLinuxExecutable candidate) "group-writable resolved parent"
                File.SetUnixFileMode(parent, enum 0o700)
                File.SetUnixFileMode(target, enum 0o757)
                Expect.isNone (HostFilePath.trustedLinuxExecutable candidate) "writable target")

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
                Sandbox.requireLinux Some (Path.GetTempPath()) |> requireOk "fixture sandbox"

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

            Expect.isError (FileTools.parseEdit """{"path":"a","old_string":"x","new_string":"x"}""") "identical edits"
            Expect.isError (FileTools.parseEdit """{"path":"a","old_string":"","new_string":"x"}""") "empty old_string"
            Expect.isError (FileTools.parseRead """{"path":"a","offset":0}""") "offsets start at 1"
            Expect.isError (FileTools.parseRead """{"path":"a","offset":"2"}""") "wrong JSON types are refused"
            Expect.isError (FileTools.parseWrite """{"path":"a"}""") "content is required"

            match FileTools.parseRead """{"path":"a"}""" with
            | Ok request -> Expect.equal (request.offset, request.limit) (1, 2000) "read defaults"
            | Error reason -> failtest reason
    ]

let private patchOf =
    function
    | Outcome.Returned [ Part.Text _; Part.Diff(preview, file) ] -> preview, file
    | result -> failtestf "Expected a diff after a text summary, got %O" result

let private diffTests =
    [
        testCase "Myers emits separate three-context hunks and bounds high edit distances"
        <| fun () ->
            let baseLines = Array.init 40 (fun index -> $"line %d{index + 1}\n")
            let edited = Array.copy baseLines
            edited[4] <- "first change\n"
            edited[36] <- "second change\n"

            let diff =
                UnifiedDiff.create "src/a.fs" (String.concat "" baseLines) (String.concat "" edited)

            Expect.stringContains diff "--- a/src/a.fs\n+++ b/src/a.fs\n@@ -2,7 +2,7 @@\n" "first hunk"
            Expect.stringContains diff "@@ -34,7 +34,7 @@\n" "second hunk"
            Expect.isFalse (diff.Contains("line 20", StringComparison.Ordinal)) "unrelated text is omitted"

            let replaced =
                UnifiedDiff.create "a" (String.replicate 50_000 "old\n") (String.replicate 50_000 "new\n")

            Expect.stringContains replaced "@@ -1,50000 +1,50000 @@\n-old\n" "one bounded fallback hunk"
            Expect.stringEnds replaced "+new\n" "full patch through EOF"

            let highDistance =
                UnifiedDiff.create "a" (String.replicate 1_001 "old\n") (String.replicate 1_001 "new\n")

            Expect.stringContains highDistance "@@ -1,1001 +1,1001 @@" "the edit-distance cap also uses the fallback"

        fileCase "write and edit return diff parts and save complete oversized previews"
        <| fun h ->
            task {
                let file = Path.Combine(h.directory, "new.txt")

                let! created =
                    run
                        (FileTools.write h.tracker)
                        h
                        (TestJson.objectValue [ "path", box ("new.txt"); "content", box ("plain\n") ])

                let patch, saved = patchOf created
                Expect.equal saved None "small patch is inline"
                Expect.stringContains patch "@@ -0,0 +1,1 @@\n+plain\n" "new file has only added lines"

                let! overwritten =
                    run
                        (FileTools.write h.tracker)
                        h
                        (TestJson.objectValue [ "path", box ("new.txt"); "content", box ("second\n") ])

                Expect.stringContains (fst (patchOf overwritten)) "-plain\n+second\n" "overwrite includes old text"

                let lines = String.replicate 900 "😀 some new content\n"

                let! edited =
                    run
                        (FileTools.edit h.tracker)
                        h
                        (TestJson.objectValue
                            [
                                "path", box ("new.txt")
                                "old_string", box ("second\n")
                                "new_string", box (lines)
                            ])

                let preview, saved = patchOf edited

                let (FileRef reference) =
                    saved |> Option.defaultWith (fun () -> failtest "expected a saved patch")

                let full = File.ReadAllText(Path.Combine(h.sessionDirectory, reference))
                Expect.isLessThanOrEqual (Encoding.UTF8.GetByteCount preview) 4_096 "preview byte bound"
                Expect.stringEnds preview "\n" "preview ends at a line boundary"
                Expect.stringStarts full preview "the stored patch continues the preview"
                Expect.stringEnds full "+😀 some new content\n" "full text is saved"
                Expect.equal (File.ReadAllText file) lines "the edit reaches the workspace"

                let binary = Path.Combine(h.directory, "binary.txt")
                File.WriteAllBytes(binary, [| 0uy; 45uy |])

                let! replaced =
                    run
                        (FileTools.write h.tracker)
                        h
                        (TestJson.objectValue [ "path", box (binary); "content", box ("text") ])

                match replaced with
                | Outcome.Returned [ Part.Text _ ] -> ()
                | result -> failtestf "Binary predecessor must not be shown in a diff: %O" result
            }

        for operation in [ "edit"; "write" ] do
            fileCase (operation + " cancellation after staging prevents commit")
            <| fun h ->
                task {
                    let path = Path.Combine(h.directory, "target.txt")
                    File.WriteAllText(path, "before")
                    use cancellation = new CancellationTokenSource()
                    let mutable staged = false

                    let context =
                        { h.context with
                            commitObservation =
                                fun commit ->
                                    staged <- Directory.GetFiles(h.directory, "*.galatea.tmp").Length = 1
                                    cancellation.Cancel()
                                    commit ()
                        }

                    let adapter, arguments =
                        if operation = "edit" then
                            FileTools.edit h.tracker,
                            args (
                                TestJson.objectValue
                                    [
                                        "path", box (path)
                                        "old_string", box ("before")
                                        "new_string", box ("after")
                                    ]
                            )
                        else
                            FileTools.write h.tracker,
                            args (TestJson.objectValue [ "path", box (path); "content", box ("after") ])

                    do!
                        Galatea.TestSupport.throwsTask<OperationCanceledException>
                            (fun () ->
                                task {
                                    let! _ = adapter.run context arguments cancellation.Token
                                    return ()
                                })
                            "cancellation inside the commit gate reaches the caller"

                    Expect.isTrue staged "temporary file was staged before cancellation"
                    Expect.equal (File.ReadAllText path) "before" "the destination is unchanged"
                    Expect.isEmpty (Directory.GetFiles(h.directory, "*.galatea.tmp")) "temporary file is removed"

                    Expect.isEmpty
                        (Directory.GetFiles(h.sessionDirectory, "*diff.patch", SearchOption.AllDirectories))
                        "no patch was saved"

                    Expect.equal
                        (h.tracker.WithWriteFile(h.context.session, path, false, fun _ _ _ bytes -> Ok bytes))
                        (Ok None)
                        "tracker has no committed observation"
                }

        fileCase "cancelled or failed writes and edits leave no saved patch"
        <| fun h ->
            task {
                let parent = Directory.CreateDirectory(Path.Combine(h.directory, "nested")).FullName
                let path = Path.Combine(parent, "target.txt")
                let before = "before\n"
                let after = String.replicate 1_000 "replacement\n"
                File.WriteAllText(path, before)

                let operations =
                    [
                        FileTools.edit h.tracker,
                        args (
                            TestJson.objectValue
                                [ "path", box (path); "old_string", box (before); "new_string", box (after) ]
                        )
                        FileTools.write h.tracker,
                        args (TestJson.objectValue [ "path", box (path); "content", box (after) ])
                    ]

                let saved () =
                    Directory.GetFiles(h.sessionDirectory, "*diff.patch", SearchOption.AllDirectories)

                use cancelled = new CancellationTokenSource()
                cancelled.Cancel()

                for adapter, arguments in operations do
                    do!
                        Galatea.TestSupport.throwsTask<OperationCanceledException>
                            (fun () ->
                                task {
                                    let! _ = adapter.run h.context arguments cancelled.Token
                                    return ()
                                })
                            "cancellation reaches the caller"

                    Expect.isEmpty (saved ()) "cancellation leaves no patch"
                    Expect.equal (File.ReadAllText path) before "cancelled operation leaves the file intact"

                let mode = File.GetUnixFileMode parent
                File.SetUnixFileMode(parent, UnixFileMode.UserRead ||| UnixFileMode.UserExecute)

                try
                    for adapter, arguments in operations do
                        do!
                            Galatea.TestSupport.throwsTask<UnauthorizedAccessException>
                                (fun () ->
                                    task {
                                        let! _ = adapter.run h.context arguments CancellationToken.None |> outcomeOf
                                        return ()
                                    })
                                "the atomic write fails in a read-only directory"

                        Expect.isEmpty (saved ()) "a failed write leaves no patch"
                        Expect.equal (File.ReadAllText path) before "failed operation leaves the file intact"
                finally
                    File.SetUnixFileMode(parent, mode)
            }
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
                        protectedPaths = []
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
                                rules
                                scope
                                {
                                    tool = "web_fetch"
                                    kind = ToolKind.Read
                                    target = Target.Url uri.AbsoluteUri
                                }

                        use pool = new WebFetchTool.Pool(handler)
                        let adapter = WebFetchTool.createWith pool (WebProxy()) decide

                        let context =
                            { h.context with
                                settings = { h.context.settings with mode = mode }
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
                        PermissionMode.Ask, ask, "//example.com//admin/users"
                        PermissionMode.Auto, ask, "/admin/users"
                        PermissionMode.Ask, allow, "/other"
                        PermissionMode.Auto, allow, "/other"
                        PermissionMode.Auto, Permissions.empty, "/other"
                        PermissionMode.Auto, Permissions.empty, "?section=2"
                    ] do
                    let! outcome, seen = fetch mode rules start location
                    Expect.stringContains (failedText outcome) "requires permission approval" location
                    Expect.equal seen [ start ] "the unapproved URL is never requested"

                for mode, rules, initial, location in
                    [
                        PermissionMode.Ask, Permissions.empty, start, "/docs/start/"
                        PermissionMode.Auto, Permissions.empty, start, "/docs/start/"
                        PermissionMode.Auto, Permissions.empty, "http://example.com/docs/start", start
                        PermissionMode.Auto, allow, start, "/docs/other"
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
                 @ diffSaveTests
                 @ readTests
                 @ editTests
                 @ fileTrackingTests
                 @ targetTests
                 @ sandboxTests
                 @ pathPermissionTests
                 @ skillTests
                 @ optionalToolTests)
            testList "integration" (fifoTests @ [ shellBoundary ] @ shellTests @ mountPolicyTests)
            testList "diff/unit" diffTests
            testList "fetch/integration" proxyTests
            testList "fetch/unit" webTests
        ]
