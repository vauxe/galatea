module Galatea.App.BackendDiscoveryTests

open System
open System.IO
open System.Net.Sockets
open System.Text
open Expecto
open Galatea.App.Transport
open Galatea.App.Fixtures

let private owner = UnixFileMode.UserRead ||| UnixFileMode.UserWrite

let tests =
    testList
        "backend discovery"
        [
            testList
                "unit"
                [
                    testCase "socket paths must be absolute, non-root, and fit the Unix byte limit" (fun () ->
                        Expect.isError (BackendDiscovery.socketPath "relative") "refuses a relative directory"
                        Expect.isError (BackendDiscovery.socketPath "/") "refuses the filesystem root"

                        withDirectorySync "discovery-" (fun root ->
                            let prefix = root + "/"
                            let remaining = 104 - Encoding.UTF8.GetByteCount(prefix + "/host.sock")
                            let path = prefix + String.replicate remaining "x"
                            Expect.isOk (BackendDiscovery.socketPath path) "accepts a 104-byte socket path"
                            Expect.isError (BackendDiscovery.socketPath (path + "x")) "refuses a 105-byte socket path"

                            Expect.isError
                                (BackendDiscovery.socketPath (path[.. path.Length - 2] + "界"))
                                "counts UTF-8 bytes"))
                    testCase "one supervisor holds a private lock even without a listening socket" (fun () ->
                        withDirectorySync "discovery-" (fun directory ->
                            do
                                use _claim = BackendDiscovery.claimSupervisor directory |> ok

                                Expect.isError
                                    (BackendDiscovery.claimSupervisor directory)
                                    BackendDiscovery.supervisorBusy

                                Expect.isNone
                                    (BackendDiscovery.running directory |> ok)
                                    "the lock alone cannot be attached"

                                Expect.equal
                                    (File.GetUnixFileMode directory)
                                    (owner ||| UnixFileMode.UserExecute)
                                    "private root"

                                Expect.equal
                                    (File.GetUnixFileMode(Path.Combine(directory, "supervisor.lock")))
                                    owner
                                    "private lock"

                            use _claim = BackendDiscovery.claimSupervisor directory |> ok
                            Expect.isNone (BackendDiscovery.running directory |> ok) "the lock is reusable"))
                    testCase "linked directories and non-socket entries are refused" (fun () ->
                        withDirectorySync "discovery-" (fun directory ->
                            let link = Path.Combine(directory, "link")
                            Directory.CreateSymbolicLink(link, directory) |> ignore
                            Expect.isError (BackendDiscovery.socketPath link) "refuses linked directories"
                            use _claim = BackendDiscovery.claimSupervisor directory |> ok
                            let path = sharedSocketPath directory
                            File.CreateSymbolicLink(path, Path.Combine(directory, "missing")) |> ignore
                            Expect.isError (BackendDiscovery.prepareSocket directory) "refuses a dangling link"
                            Expect.isError (BackendDiscovery.running directory) "discovery refuses a dangling link"
                            File.Delete path
                            Directory.CreateDirectory path |> ignore
                            Expect.isError (BackendDiscovery.prepareSocket directory) "refuses a directory"
                            Directory.Delete path
                            File.WriteAllText(path, "keep")
                            Expect.isError (BackendDiscovery.prepareSocket directory) "refuses a regular file"
                            Expect.equal (File.ReadAllText path) "keep" "keeps a regular file intact"))
                ]
            testList
                "integration"
                [
                    testCase "a live v1 greeting rejects attachment without launching a second host" (fun () ->
                        withDirectorySync "discovery-" (fun directory ->
                            let path = BackendDiscovery.prepareSocket directory |> ok

                            use listener =
                                new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

                            listener.Bind(UnixDomainSocketEndPoint path)
                            File.SetUnixFileMode(path, owner)
                            listener.Listen 1

                            let serve =
                                task {
                                    use! peer = listener.AcceptAsync()
                                    use stream = new NetworkStream(peer)

                                    do!
                                        stream.WriteAsync(
                                            Encoding.UTF8.GetBytes(
                                                """{"kind":"host","host":{"instance":"old","mode":{"kind":"shared"}}}"""
                                                + "\n"
                                            )
                                        )
                                }

                            let result =
                                SocketClientConnection
                                    .Connect(directory, Threading.CancellationToken.None)
                                    .GetAwaiter()
                                    .GetResult()

                            serve.GetAwaiter().GetResult()

                            match result with
                            | Error detail ->
                                Expect.stringContains detail "running host speaks v1" "version-specific diagnosis"
                            | Ok _ -> failtest "v2 client attached to a v1 host"

                            Expect.isFalse
                                (File.Exists(BackendDiscovery.supervisorLog directory))
                                "no background launch"))
                    testCase "socket preparation leaves the stale endpoint in place until publication" (fun () ->
                        withDirectorySync "discovery-" (fun directory ->
                            use _claim = BackendDiscovery.claimSupervisor directory |> ok
                            let path = leaveStaleSocket directory

                            Expect.isNone
                                (BackendDiscovery.running directory |> ok)
                                "a bound path without a listener is stale"

                            Expect.isTrue (File.Exists path) "discovery leaves the stale socket in place"
                            Expect.equal (BackendDiscovery.prepareSocket directory |> ok) path "prepares the path"

                            Expect.isTrue
                                (File.Exists path)
                                "preparation preserves the stale entry for atomic replacement"))
                    testCase "discovery requires private permissions before returning a live path" (fun () ->
                        withDirectorySync "discovery-" (fun directory ->
                            use _claim = BackendDiscovery.claimSupervisor directory |> ok
                            let path = BackendDiscovery.prepareSocket directory |> ok

                            use listener =
                                new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

                            listener.Bind(UnixDomainSocketEndPoint path)
                            File.SetUnixFileMode(path, owner)
                            Expect.isNone (BackendDiscovery.running directory |> ok) "waits until listen"
                            listener.Listen 4

                            Expect.equal
                                (BackendDiscovery.running directory |> ok)
                                (Some path)
                                "accepts a private listener"

                            File.SetUnixFileMode(path, owner ||| UnixFileMode.GroupRead)
                            Expect.isError (BackendDiscovery.running directory) "refuses a shared socket"
                            File.SetUnixFileMode(path, owner)

                            File.SetUnixFileMode(
                                directory,
                                owner ||| UnixFileMode.UserExecute ||| UnixFileMode.GroupExecute
                            )

                            Expect.isError (BackendDiscovery.running directory) "refuses a shared directory"))
                ]
        ]
