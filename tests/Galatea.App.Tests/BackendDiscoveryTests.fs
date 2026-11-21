module Galatea.App.BackendDiscoveryTests

open System
open System.IO
open System.Security.AccessControl
open System.Security.Principal
open System.Text
open Expecto
open Galatea.App.Fixtures
open Galatea.App.Transport

let private ok value = Result.defaultWith failtest value

let private createOwnedDirectory path =
    let directory = Directory.CreateDirectory path

    if OperatingSystem.IsWindows() then
        // Elevated runners can otherwise assign the Administrators group as owner.
        use identity = WindowsIdentity.GetCurrent()
        let security = FileSystemAclExtensions.GetAccessControl directory
        security.SetOwner(nonNull identity.User)
        FileSystemAclExtensions.SetAccessControl(directory, security)

let private fixture action =
    let root = TestPaths.temporaryPath "galatea-discovery-"
    createOwnedDirectory root

    try
        action root
    finally
        Directory.Delete(root, true)

let private endpoint () : BackendEndpoint =
    { instance = Guid.NewGuid().ToString("N")
      endpoint = "http://127.0.0.1:7341/"
      accessKey = String.replicate 64 "a" }

let private shared () = HostRecord.Shared(endpoint ())

let private recordPath (directory: string) (instance: string) =
    Path.Combine(directory, "hosts", instance + ".json")

let private encode (value: BackendEndpoint) =
    json
        {| instance = value.instance
           endpoint = value.endpoint
           access_key = value.accessKey |}

let tests =
    testList
        "backend discovery"
        [ testList
              "unit"
              [ testCase "invalid application paths return discovery refusals" (fun () ->
                    Expect.isError (BackendDiscovery.list "relative") "relative discovery path is refused"

                    fixture (fun root ->
                        let file = Path.Combine(root, "file")
                        File.WriteAllText(file, "retained")

                        Expect.isError
                            (BackendDiscovery.list file)
                            "a regular file cannot be an application directory"

                        Expect.isError
                            (BackendDiscovery.publish file (shared ()))
                            "publication refuses a regular file"

                        Expect.equal (File.ReadAllText file) "retained" "refusal preserves the existing file"))
                testCase "each live host has its own record, removed when its publication ends" (fun () ->
                    fixture (fun root ->
                        let directory = Path.Combine(root, "app")
                        Expect.isEmpty (BackendDiscovery.list directory |> ok) "first launch has no record"
                        let first = shared ()
                        let second = HostRecord.Standalone(Guid.NewGuid().ToString("N"))
                        let firstPublication = BackendDiscovery.publish directory first |> ok
                        use secondPublication = BackendDiscovery.publish directory second |> ok

                        Expect.equal
                            (BackendDiscovery.list directory |> ok |> Set.ofList)
                            (Set.ofList [ first; second ])
                            "both hosts are listed"

                        if not (OperatingSystem.IsWindows()) then
                            Expect.equal
                                (File.GetUnixFileMode(Path.Combine(directory, "hosts")))
                                (UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute)
                                "the registry is owner-private"

                            Expect.equal
                                (File.GetUnixFileMode(recordPath directory first.Instance))
                                (UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
                                "key file is owner-private"

                        (firstPublication :> IDisposable).Dispose()

                        Expect.equal
                            (BackendDiscovery.list directory |> ok)
                            [ second ]
                            "ending removes only its record"

                        (secondPublication :> IDisposable).Dispose()
                        Expect.isEmpty (BackendDiscovery.list directory |> ok) "no host remains"

                        Expect.isEmpty
                            (Directory.GetFiles(Path.Combine(directory, "hosts")))
                            "records, locks, and staging files are cleaned"))
                testCase "one supervisor holds the application directory until it releases the lock" (fun () ->
                    fixture (fun root ->
                        let directory = Path.Combine(root, "app")
                        let first = BackendDiscovery.claimSupervisor directory |> ok

                        Expect.isError
                            (BackendDiscovery.claimSupervisor directory)
                            "a second supervisor is refused while the first runs"

                        first.Dispose()
                        use _again = BackendDiscovery.claimSupervisor directory |> ok
                        Expect.isEmpty (BackendDiscovery.list directory |> ok) "the lock is not a host record"))
                testCase "a record whose host stopped is removed by readers" (fun () ->
                    fixture (fun root ->
                        let directory = Path.Combine(root, "app")
                        let live = shared ()
                        use _live = BackendDiscovery.publish directory live |> ok
                        let stopped = endpoint ()
                        File.WriteAllText(recordPath directory stopped.instance, encode stopped)

                        File.WriteAllText(
                            Path.Combine(directory, "hosts", stopped.instance + ".lock"),
                            "released by a crash"
                        )

                        Expect.equal (BackendDiscovery.list directory |> ok) [ live ] "only the live host is listed"

                        Expect.isFalse
                            (File.Exists(recordPath directory stopped.instance))
                            "the stopped host's record is removed"))
                testCase "selection names a single shared host or lists the candidates" (fun () ->
                    let a = endpoint ()
                    let b = endpoint ()
                    let standalone = HostRecord.Standalone(Guid.NewGuid().ToString("N"))
                    Expect.equal (BackendDiscovery.select None []) (Error None) "no host"

                    Expect.equal
                        (BackendDiscovery.select None [ standalone ])
                        (Error None)
                        "a standalone host is not attachable"

                    Expect.equal
                        (BackendDiscovery.select None [ standalone; HostRecord.Shared a ])
                        (Ok a)
                        "the only shared host is chosen"

                    match BackendDiscovery.select None [ HostRecord.Shared a; HostRecord.Shared b ] with
                    | Error(Some listing) ->
                        Expect.stringContains listing a.instance "first candidate is listed"
                        Expect.stringContains listing b.instance "second candidate is listed"
                    | other -> failtestf "expected a listing, got %A" other

                    Expect.equal
                        (BackendDiscovery.select
                            (Some(b.instance.Substring(0, 12)))
                            [ HostRecord.Shared a; HostRecord.Shared b ])
                        (Ok b)
                        "an instance prefix selects one host")
                testCase
                    "discovery refuses remote endpoints and malformed records without echoing credentials"
                    (fun () ->
                        fixture (fun root ->
                            let valid = endpoint ()
                            use _publication = BackendDiscovery.publish root (HostRecord.Shared valid) |> ok
                            let path = recordPath root valid.instance

                            let invalid =
                                [ for ep in
                                      [ "https://127.0.0.1:7341/"
                                        "http://localhost:7341/"
                                        "http://192.0.2.1:7341/"
                                        "http://127.0.0.1:7341/path"
                                        "http://user:secret@127.0.0.1:7341/"
                                        "http://127.0.0.1:7341/?key=secret"
                                        "http://127.0.0.1:7341/#secret"
                                        "http://127.0.0.1:0/" ] -> encode { valid with endpoint = ep }
                                  yield
                                      encode
                                          { valid with
                                              accessKey = "secret_marker" }
                                  yield
                                      encode
                                          { valid with
                                              instance = Guid.NewGuid().ToString("N") }
                                  yield "{"
                                  yield (encode valid).Replace("{", "{\"unknown\":true,")
                                  yield (encode valid).Replace("{", "{\"instance\":\"duplicate\",") ]

                            for raw in invalid do
                                File.WriteAllText(path, raw)
                                let mutable refused = false

                                try
                                    BackendDiscovery.list root |> ignore
                                with error ->
                                    refused <- true
                                    let text = error.ToString()
                                    Expect.isFalse (text.Contains "secret") "error text does not echo record contents"

                                    Expect.isFalse
                                        (text.Contains valid.accessKey)
                                        "error text never echoes the access key"

                                Expect.isTrue refused "invalid live records fail closed"

                            File.WriteAllBytes(path, [| 0xffuy |])
                            Expect.throws (fun () -> BackendDiscovery.list root |> ignore) "invalid UTF-8 is refused"
                            File.WriteAllText(path, String.replicate 16_385 "x", UTF8Encoding false)

                            Expect.throws
                                (fun () -> BackendDiscovery.list root |> ignore)
                                "record reads have a byte bound"))
                testCase "discovery distinguishes unrestricted and empty Windows DACLs" (fun () ->
                    if not (OperatingSystem.IsWindows()) then
                        Tests.skiptest "Windows security descriptor APIs"

                    for flags in [ ControlFlags.None; ControlFlags.DiscretionaryAclPresent ] do
                        let descriptor = RawSecurityDescriptor(flags, null, null, null, null)

                        Expect.isError
                            (BackendDiscovery.requireDacl descriptor)
                            "absent and null DACLs allow unrestricted access"

                    BackendDiscovery.requireDacl (
                        RawSecurityDescriptor(
                            ControlFlags.DiscretionaryAclPresent,
                            null,
                            null,
                            null,
                            RawAcl(GenericAcl.AclRevision, 0)
                        )
                    )
                    |> ok)
                testCase "discovery rejects shared permissions and symbolic links" (fun () ->
                    if OperatingSystem.IsWindows() then
                        Tests.skiptest "Unix permission and link checks"

                    fixture (fun root ->
                        let directory = Path.Combine(root, "app")
                        let value = shared ()
                        use _publication = BackendDiscovery.publish directory value |> ok
                        let path = recordPath directory value.Instance
                        let hosts = Path.Combine(directory, "hosts")
                        let owner = UnixFileMode.UserRead ||| UnixFileMode.UserWrite
                        File.SetUnixFileMode(path, owner ||| UnixFileMode.GroupRead)

                        Expect.isError (BackendDiscovery.list directory) "shared key files are refused"

                        File.SetUnixFileMode(path, owner)
                        File.SetUnixFileMode(hosts, owner ||| UnixFileMode.UserExecute ||| UnixFileMode.GroupExecute)

                        Expect.isError (BackendDiscovery.list directory) "shared registries are refused"

                        File.SetUnixFileMode(hosts, owner ||| UnixFileMode.UserExecute)
                        let link = Path.Combine(root, "linked-app")
                        Directory.CreateSymbolicLink(link, directory) |> ignore

                        Expect.isError (BackendDiscovery.list link) "linked application directory is refused"

                        Expect.isError
                            (BackendDiscovery.publish link (shared ()))
                            "publication does not follow a directory link"

                        Directory.Delete link
                        let target = Path.Combine(root, "target")
                        File.WriteAllText(target, "keep")
                        File.Delete path
                        File.CreateSymbolicLink(path, target) |> ignore

                        Expect.isError (BackendDiscovery.list directory) "linked records are refused"
                        Expect.equal (File.ReadAllText target) "keep" "link targets remain unchanged"
                        File.Delete path)) ] ]
