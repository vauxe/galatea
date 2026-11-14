module Galatea.App.BackendDiscoveryTests

open System
open System.IO
open System.Security.AccessControl
open System.Security.Principal
open System.Text
open Expecto
open Galatea.App.Fixtures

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
                    Expect.isError (BackendDiscovery.read "relative") "relative discovery path is refused"

                    fixture (fun root ->
                        let file = Path.Combine(root, "file")
                        File.WriteAllText(file, "retained")

                        Expect.isError
                            (BackendDiscovery.read file)
                            "a regular file cannot be an application directory"

                        Expect.isError
                            (BackendDiscovery.publish file (endpoint ()))
                            "publication refuses a regular file"

                        Expect.equal (File.ReadAllText file) "retained" "refusal preserves the existing file"))
                testCase "discovery replacement and removal preserve instance ownership" (fun () ->
                    fixture (fun root ->
                        let directory = Path.Combine(root, "app")
                        Expect.isNone (BackendDiscovery.read directory |> ok) "first launch has no record"
                        createOwnedDirectory directory
                        Expect.isNone (BackendDiscovery.read directory |> ok) "an existing directory needs no record"
                        let first = endpoint ()
                        BackendDiscovery.publish directory first |> ok

                        Expect.equal
                            (BackendDiscovery.read directory |> ok)
                            (Some first)
                            "published instance roundtrips"

                        if not (OperatingSystem.IsWindows()) then
                            Expect.equal
                                (File.GetUnixFileMode directory)
                                (UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute)
                                "publication tightens an existing application directory"

                            Expect.equal
                                (File.GetUnixFileMode(Path.Combine(directory, "backend.json")))
                                (UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
                                "key file is owner-private"

                        let second =
                            { endpoint () with
                                endpoint = "http://[::1]:7342/" }

                        BackendDiscovery.publish directory second |> ok
                        BackendDiscovery.remove directory first.instance

                        Expect.equal
                            (BackendDiscovery.read directory |> ok)
                            (Some second)
                            "old owner cannot remove the new record"

                        BackendDiscovery.remove directory second.instance
                        Expect.isNone (BackendDiscovery.read directory |> ok) "current owner removes its own record"
                        Expect.isEmpty (Directory.GetFiles directory) "atomic staging files are cleaned"))
                testCase
                    "discovery refuses remote endpoints and malformed records without echoing credentials"
                    (fun () ->
                        fixture (fun root ->
                            let valid = endpoint ()
                            BackendDiscovery.publish root valid |> ok
                            let path = Path.Combine(root, "backend.json")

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
                                  yield encode { valid with instance = "invalid" }
                                  yield "{"
                                  yield (encode valid).Replace("{", "{\"unknown\":true,")
                                  yield (encode valid).Replace("{", "{\"instance\":\"duplicate\",") ]

                            for raw in invalid do
                                File.WriteAllText(path, raw)
                                let mutable refused = false

                                try
                                    BackendDiscovery.read root |> ignore
                                with error ->
                                    refused <- true
                                    let text = error.ToString()
                                    Expect.isFalse (text.Contains "secret") "error text does not echo record contents"

                                    Expect.isFalse
                                        (text.Contains valid.accessKey)
                                        "error text never echoes the access key"

                                Expect.isTrue refused "invalid existing records fail closed"

                            File.WriteAllBytes(path, [| 0xffuy |])
                            Expect.throws (fun () -> BackendDiscovery.read root |> ignore) "invalid UTF-8 is refused"
                            File.WriteAllText(path, String.replicate 16_385 "x", UTF8Encoding false)

                            Expect.throws
                                (fun () -> BackendDiscovery.read root |> ignore)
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
                        let value = endpoint ()
                        BackendDiscovery.publish directory value |> ok
                        let path = Path.Combine(directory, "backend.json")
                        let owner = UnixFileMode.UserRead ||| UnixFileMode.UserWrite
                        File.SetUnixFileMode(path, owner ||| UnixFileMode.GroupRead)

                        Expect.isError (BackendDiscovery.read directory) "shared key files are refused"

                        File.SetUnixFileMode(path, owner)

                        File.SetUnixFileMode(
                            directory,
                            owner ||| UnixFileMode.UserExecute ||| UnixFileMode.GroupExecute
                        )

                        Expect.isError (BackendDiscovery.read directory) "shared directories are refused"

                        BackendDiscovery.publish directory value |> ok
                        let link = Path.Combine(root, "linked-app")
                        Directory.CreateSymbolicLink(link, directory) |> ignore

                        Expect.isError (BackendDiscovery.read link) "linked application directory is refused"

                        Expect.isError
                            (BackendDiscovery.publish link value)
                            "publication does not follow a directory link"

                        Directory.Delete link
                        let target = Path.Combine(root, "target")
                        File.WriteAllText(target, "keep")
                        File.Delete path
                        File.CreateSymbolicLink(path, target) |> ignore

                        Expect.isError (BackendDiscovery.read directory) "linked records are refused"

                        Expect.isError
                            (BackendDiscovery.publish directory value)
                            "publication rejects existing record links"

                        Expect.equal (File.ReadAllText target) "keep" "link targets remain unchanged"
                        File.Delete target

                        Expect.isError
                            (BackendDiscovery.publish directory value)
                            "dangling record links are also refused")) ] ]
