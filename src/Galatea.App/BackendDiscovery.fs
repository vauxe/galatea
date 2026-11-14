namespace Galatea.App

open System
open System.IO
open System.Net
open System.Runtime.InteropServices
open System.Security.AccessControl
open System.Security.Principal
open System.Text.Json
open Galatea.Core
open ResultWorkflow

type internal BackendEndpoint =
    { instance: string
      endpoint: string
      accessKey: string }

module internal BackendDiscovery =
    // Fixed native prefixes; the unused tail accommodates the complete OS structure.
    [<Struct; StructLayout(LayoutKind.Sequential, Size = 256)>]
    type private LinuxStatus =
        val mutable mask: uint32
        val mutable blockSize: uint32
        val mutable attributes: uint64
        val mutable links: uint32
        val mutable owner: uint32

    [<Struct; StructLayout(LayoutKind.Sequential, Size = 256)>]
    type private DarwinStatus =
        val mutable device: uint32
        val mutable mode: uint16
        val mutable links: uint16
        val mutable inode: uint64
        val mutable owner: uint32

    module private Native =
        [<DllImport("libc", SetLastError = true)>]
        extern uint32 geteuid()

        [<DllImport("libc", SetLastError = true)>]
        extern int statx(int directory, string path, int flags, uint32 mask, LinuxStatus& status)

        [<DllImport("libc", SetLastError = true)>]
        extern int lstat(string path, DarwinStatus& status)

        [<DllImport("libc", EntryPoint = "lstat$INODE64", SetLastError = true)>]
        extern int lstatInode64(string path, DarwinStatus& status)

    let private fileMode = UnixFileMode.UserRead ||| UnixFileMode.UserWrite
    let private directoryMode = fileMode ||| UnixFileMode.UserExecute

    let private sharedModes =
        UnixFileMode.GroupRead
        ||| UnixFileMode.GroupWrite
        ||| UnixFileMode.GroupExecute
        ||| UnixFileMode.OtherRead
        ||| UnixFileMode.OtherWrite
        ||| UnixFileMode.OtherExecute

    let private invalidRecord () =
        raise (InvalidDataException "Backend discovery record is invalid.")

    let private directoryPath (directory: string) =
        result {
            do! check (Path.IsPathFullyQualified directory) "The application directory must be absolute."
            let path = Path.GetFullPath directory |> Path.TrimEndingDirectorySeparator

            do!
                check
                    (not (isNull (Directory.GetParent path)))
                    "The application directory must not be a filesystem root."

            return path
        }

    let private attributes (path: string) =
        let value = File.GetAttributes path

        check
            (not (value.HasFlag FileAttributes.ReparsePoint))
            "Backend discovery cannot use linked directories or files."
        |> Result.map (fun () -> value)

    let private userSid () =
        use identity = WindowsIdentity.GetCurrent()

        identity.User
        |> Option.ofObj
        |> Option.defaultWith (fun () -> raise (IOException "The current user identity is unavailable."))

    let private windowsSecurity path isDirectory =
        if isDirectory then
            FileSystemAclExtensions.GetAccessControl(DirectoryInfo path) :> FileSystemSecurity
        else
            FileSystemAclExtensions.GetAccessControl(FileInfo path) :> FileSystemSecurity

    let private requireOwner path isDirectory =
        let owned =
            if OperatingSystem.IsWindows() then
                let owner = (windowsSecurity path isDirectory).GetOwner(typeof<SecurityIdentifier>)
                owner = userSid ()
            else
                let owner =
                    if OperatingSystem.IsLinux() || OperatingSystem.IsAndroid() then
                        let mutable status = Unchecked.defaultof<LinuxStatus>

                        if
                            Native.statx (-100, path, 0x100, 0x8u, &status) <> 0
                            || status.mask &&& 0x8u = 0u
                        then
                            raise (IOException "Cannot verify backend discovery ownership.")

                        status.owner
                    elif OperatingSystem.IsMacOS() then
                        let mutable status = Unchecked.defaultof<DarwinStatus>

                        let result =
                            if RuntimeInformation.ProcessArchitecture = Architecture.Arm64 then
                                Native.lstat (path, &status)
                            else
                                Native.lstatInode64 (path, &status)

                        if result <> 0 then
                            raise (IOException "Cannot verify backend discovery ownership.")

                        status.owner
                    else
                        raise (
                            PlatformNotSupportedException "Private backend discovery is unsupported on this platform."
                        )

                owner = Native.geteuid ()

        check owned "Backend discovery must belong to the current user."

    let internal requireDacl (descriptor: RawSecurityDescriptor) =
        check
            (descriptor.ControlFlags.HasFlag ControlFlags.DiscretionaryAclPresent
             && (descriptor.DiscretionaryAcl |> Option.ofObj |> Option.isSome))
            "Backend discovery must have an explicit access-control list."

    let private requirePrivate path isDirectory =
        result {
            do! requireOwner path isDirectory

            if OperatingSystem.IsWindows() then
                let security = windowsSecurity path isDirectory

                do!
                    RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0)
                    |> requireDacl

                let user = userSid ()

                for rule in
                    security.GetAccessRules(true, true, typeof<SecurityIdentifier>)
                    |> Seq.cast<AuthorizationRule> do
                    match rule with
                    | :? FileSystemAccessRule as access ->
                        do!
                            check
                                (access.AccessControlType <> AccessControlType.Allow
                                 || access.IdentityReference = user)
                                "Backend discovery permissions must allow only the current user."
                    | _ -> return! Error "Backend discovery permissions could not be verified."
            else
                do!
                    check
                        (File.GetUnixFileMode path &&& sharedModes = enum<UnixFileMode> 0)
                        "Backend discovery permissions must allow only the current user."
        }

    let private directorySecurity () =
        let security = DirectorySecurity()
        let user = userSid ()
        security.SetOwner user
        security.SetAccessRuleProtection(true, false)

        security.AddAccessRule(
            FileSystemAccessRule(
                user,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit ||| InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow
            )
        )

        security

    let private secureDirectory path =
        result {
            if not (Directory.Exists path || File.Exists path) then
                if OperatingSystem.IsWindows() then
                    FileSystemAclExtensions.Create(DirectoryInfo path, directorySecurity ())
                else
                    Directory.CreateDirectory(path, directoryMode) |> ignore

            let! found = attributes path
            do! check (found.HasFlag FileAttributes.Directory) "The application directory is not a directory."
            do! requireOwner path true

            if OperatingSystem.IsWindows() then
                FileSystemAclExtensions.SetAccessControl(DirectoryInfo path, directorySecurity ())
            else
                File.SetUnixFileMode(path, directoryMode)

            return! requirePrivate path true
        }

    let private validate (value: BackendEndpoint) =
        let parsed, _ = Guid.TryParseExact(value.instance, "N")

        let validKey =
            value.accessKey.Length = 64 && Seq.forall Char.IsAsciiHexDigit value.accessKey

        let validEndpoint =
            match Uri.TryCreate(value.endpoint, UriKind.Absolute) with
            | true, uri ->
                uri
                |> Option.ofObj
                |> Option.exists (fun uri ->
                    uri.Scheme = "http"
                    && uri.AbsolutePath = "/"
                    && uri.Query = ""
                    && uri.Fragment = ""
                    && uri.UserInfo = ""
                    && uri.Port > 0
                    && (match IPAddress.TryParse uri.Host with
                        | true, address -> address |> Option.ofObj |> Option.exists IPAddress.IsLoopback
                        | _ -> false))
            | _ -> false

        if not (parsed && validKey && validEndpoint) then
            invalidRecord ()

        value

    let private readBytes path =
        if OperatingSystem.IsWindows() then
            // Readers must allow the owner to atomically replace a stale record.
            use input =
                new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read ||| FileShare.Delete)

            if input.Length > 16_384L then
                invalidRecord ()

            let bytes = Array.zeroCreate<byte> (int input.Length)
            input.ReadExactly bytes

            if input.ReadByte() <> -1 then
                invalidRecord ()

            bytes
        else
            BoundedIO.readDirectFile 16_384 "Backend discovery record" path

    let read directory =
        result {
            let! directory = directoryPath directory
            let path = Path.Combine(directory, "backend.json")

            try
                let! found = attributes directory
                do! check (found.HasFlag FileAttributes.Directory) "The application directory is not a directory."
                let! record = attributes path

                if record.HasFlag FileAttributes.Directory then
                    invalidRecord ()

                do! requirePrivate directory true
                do! requirePrivate path false
                let bytes = readBytes path

                let root =
                    MachineJson.parseObject "Backend discovery record" (Utf8.decode bytes)
                    |> Result.defaultWith (fun _ -> invalidRecord ())

                if
                    root.EnumerateObject() |> Seq.map _.Name |> Set.ofSeq
                    <> set [ "instance"; "endpoint"; "access_key" ]
                then
                    invalidRecord ()

                let text name =
                    JsonValue.tryString (root.GetProperty(name: string))
                    |> Option.defaultWith invalidRecord

                return
                    Some(
                        validate
                            { instance = text "instance"
                              endpoint = text "endpoint"
                              accessKey = text "access_key" }
                    )
            with
            | :? FileNotFoundException
            | :? DirectoryNotFoundException -> return None
        }

    let publish directory value =
        result {
            validate value |> ignore
            let! directory = directoryPath directory
            do! secureDirectory directory
            let path = Path.Combine(directory, "backend.json")

            do!
                result {
                    try
                        let! _ = attributes path
                        return! requirePrivate path false
                    with :? FileNotFoundException ->
                        return ()
                }

            let temporary = Path.Combine(directory, ".backend-" + Guid.NewGuid().ToString("N"))

            try
                do
                    use output =
                        if OperatingSystem.IsWindows() then
                            let security = FileSecurity()
                            let user = userSid ()
                            security.SetOwner user
                            security.SetAccessRuleProtection(true, false)

                            security.AddAccessRule(
                                FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow)
                            )

                            FileSystemAclExtensions.Create(
                                FileInfo temporary,
                                FileMode.CreateNew,
                                FileSystemRights.Write,
                                FileShare.None,
                                4096,
                                FileOptions.None,
                                security
                            )
                        else
                            new FileStream(
                                temporary,
                                FileStreamOptions(
                                    Mode = FileMode.CreateNew,
                                    Access = FileAccess.Write,
                                    Share = FileShare.None,
                                    UnixCreateMode = fileMode
                                )
                            )

                    let bytes =
                        JsonSerializer.SerializeToUtf8Bytes
                            {| instance = value.instance
                               endpoint = value.endpoint
                               access_key = value.accessKey |}

                    output.Write bytes
                    output.Flush true

                File.Move(temporary, path, true)
            finally
                if File.Exists temporary then
                    File.Delete temporary

        }

    let remove directory instance =
        match read directory with
        | Error detail -> raise (IOException detail)
        | Ok(Some value) when value.instance = instance -> File.Delete(Path.Combine(directory, "backend.json"))
        | Ok _ -> ()
