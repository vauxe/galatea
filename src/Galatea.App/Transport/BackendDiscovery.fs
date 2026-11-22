namespace Galatea.App.Transport

open System
open System.IO
open System.Net
open System.Runtime.InteropServices
open System.Security.AccessControl
open System.Security.Principal
open System.Text.Json
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow

type DiscoveryDto =
    { instance: string
      endpoint: string option
      access_key: string option }

/// A shared host's private endpoint.
type internal BackendEndpoint =
    { instance: string
      endpoint: string
      accessKey: string }

/// One live host of an application data directory. Only shared hosts accept client connections.
[<RequireQualifiedAccess>]
type internal HostRecord =
    | Standalone of instance: string
    | Shared of BackendEndpoint

    member this.Instance =
        match this with
        | Standalone instance -> instance
        | Shared endpoint -> endpoint.instance

/// A published host record. The host holds its liveness lock until disposal, which removes the record;
/// a crashed host's lock is released by the operating system and readers remove its record.
type internal Publication(record: string, lockPath: string, held: FileStream) =
    interface IDisposable with
        member _.Dispose() =
            File.Delete record
            held.Dispose()

            try
                File.Delete lockPath
            with :? IOException ->
                // A reader holds the released lock for a moment; it removes the file itself.
                ()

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

    let private validInstance (instance: string) =
        let parsed, _ = Guid.TryParseExact(instance, "N")
        parsed

    let private validate (value: BackendEndpoint) =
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

        if not (validInstance value.instance && validKey && validEndpoint) then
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

    let private hostsPath directory = Path.Combine(directory, "hosts")

    /// Whether the host that wrote a record still holds its lock. The probe opens an existing lock only, so it
    /// never creates one, and a host takes its lock before it writes its record.
    let private live (hosts: string) (instance: string) =
        try
            use _probe =
                new FileStream(
                    Path.Combine(hosts, instance + ".lock"),
                    FileMode.Open,
                    FileAccess.ReadWrite,
                    FileShare.None
                )

            false
        with
        | :? FileNotFoundException -> false
        | :? IOException -> true

    let private removeStale (hosts: string) (instance: string) =
        for path in
            [ Path.Combine(hosts, instance + ".json")
              Path.Combine(hosts, instance + ".lock") ] do
            try
                File.Delete path
            with :? IOException ->
                ()

    let private decodeRecord instance path =
        result {
            let! record = attributes path

            if record.HasFlag FileAttributes.Directory then
                invalidRecord ()

            do! requirePrivate path false

            let dto =
                StrictJson.decode<DiscoveryDto> (Utf8.decode (readBytes path))
                |> Result.defaultWith (fun _ -> invalidRecord ())

            if not (validInstance dto.instance) || dto.instance <> instance then
                invalidRecord ()

            return
                match dto.endpoint, dto.access_key with
                | Some endpoint, Some key ->
                    HostRecord.Shared(
                        validate
                            { instance = dto.instance
                              endpoint = endpoint
                              accessKey = key }
                    )
                | None, None -> HostRecord.Standalone dto.instance
                | _ -> invalidRecord ()
        }

    let private liveRecords (hosts: string) =
        result {
            let! found = attributes hosts
            do! check (found.HasFlag FileAttributes.Directory) "The host registry is not a directory."
            do! requirePrivate hosts true

            return!
                Directory.EnumerateFiles(hosts, "*.json")
                |> Seq.map (fun path -> Path.GetFileNameWithoutExtension path |> nonNull, path)
                |> Seq.sortBy fst
                |> Seq.toList
                |> List.choose (fun (instance, path) ->
                    if not (live hosts instance) then
                        removeStale hosts instance
                        None
                    else
                        try
                            Some(decodeRecord instance path)
                        with :? FileNotFoundException ->
                            // The host removed its record after the probe.
                            None)
                |> traverse id
        }

    /// Every live host of an application data directory. Records of stopped hosts are removed.
    let list directory =
        result {
            let! directory = directoryPath directory
            let hosts = hostsPath directory

            if Directory.Exists directory || File.Exists directory then
                let! application = attributes directory

                do! check (application.HasFlag FileAttributes.Directory) "The application directory is not a directory."

            if Directory.Exists hosts || File.Exists hosts then
                return! liveRecords hosts
            else
                return []
        }

    /// Pure: the shared host a client attaches to. An instance prefix selects one; without it, exactly one
    /// shared host must be running.
    let select (instance: string option) (records: HostRecord list) =
        let shared =
            records
            |> List.choose (function
                | HostRecord.Shared endpoint -> Some endpoint
                | HostRecord.Standalone _ -> None)

        let candidates =
            match instance with
            | Some prefix -> shared |> List.filter _.instance.StartsWith(prefix, StringComparison.Ordinal)
            | None -> shared

        match candidates with
        | [ endpoint ] -> Ok endpoint
        | [] -> Error None
        | many ->
            many
            |> List.map (fun endpoint -> "  " + endpoint.instance + "  " + endpoint.endpoint)
            |> String.concat "\n"
            |> Some
            |> Error

    let private writePrivate (path: string) (bytes: byte[]) =
        let temporary =
            Path.Combine(Path.GetDirectoryName path |> nonNull, ".record-" + Guid.NewGuid().ToString("N"))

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

                output.Write bytes
                output.Flush true

            File.Move(temporary, path, true)
        finally
            if File.Exists temporary then
                File.Delete temporary

    /// Takes the liveness lock, then writes the record; a failed write releases the lock.
    let private create (hosts: string) (record: HostRecord) =
        let lockPath = Path.Combine(hosts, record.Instance + ".lock")
        let path = Path.Combine(hosts, record.Instance + ".json")

        let options =
            FileStreamOptions(Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None)

        if not (OperatingSystem.IsWindows()) then
            options.UnixCreateMode <- fileMode

        let held = new FileStream(lockPath, options)

        // Absent members, not nulls: readers decode strictly.
        let bytes =
            match record with
            | HostRecord.Shared endpoint ->
                JsonSerializer.SerializeToUtf8Bytes
                    {| instance = endpoint.instance
                       endpoint = endpoint.endpoint
                       access_key = endpoint.accessKey |}
            | HostRecord.Standalone instance -> JsonSerializer.SerializeToUtf8Bytes {| instance = instance |}

        try
            writePrivate path bytes
        with _ ->
            held.Dispose()
            File.Delete lockPath
            reraise ()

        new Publication(path, lockPath, held)

    let supervisorBusy =
        "A background host is already running for this application directory."

    /// Takes the application directory's supervisor lock, or refuses while another supervisor holds it.
    /// The operating system releases the lock when its holder exits.
    let claimSupervisor directory =
        result {
            let! directory = directoryPath directory
            let hosts = hostsPath directory
            do! secureDirectory directory
            do! secureDirectory hosts

            let options =
                FileStreamOptions(Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None)

            if not (OperatingSystem.IsWindows()) then
                options.UnixCreateMode <- fileMode

            let! held =
                try
                    Ok(new FileStream(Path.Combine(hosts, "supervisor.lock"), options))
                with :? IOException ->
                    Error supervisorBusy

            return held :> IDisposable
        }

    /// The private log of the background host.
    let supervisorLog directory =
        Path.Combine(hostsPath directory, "supervisor.log")

    /// Publishes this host's record. The returned publication owns the record and its liveness lock.
    let publish directory (record: HostRecord) =
        result {
            match record with
            | HostRecord.Shared endpoint -> validate endpoint |> ignore
            | HostRecord.Standalone instance ->
                if not (validInstance instance) then
                    invalidRecord ()

            let! directory = directoryPath directory
            let hosts = hostsPath directory
            do! secureDirectory directory
            do! secureDirectory hosts
            return create hosts record
        }
