namespace Galatea.App.Transport

open System
open System.IO
open System.Net.Sockets
open System.Runtime.InteropServices
open System.Text
open Galatea.App.Common.ResultWorkflow

module internal BackendDiscovery =
    // Fixed native prefixes; the unused tail accommodates the complete OS structure.
    [<Struct; StructLayout(LayoutKind.Sequential, Size = 256)>]
    type private LinuxStatus =
        val mutable mask: uint32
        val mutable blockSize: uint32
        val mutable attributes: uint64
        val mutable links: uint32
        val mutable owner: uint32
        val mutable group: uint32
        val mutable mode: uint16

    [<Struct; StructLayout(LayoutKind.Sequential, Size = 256)>]
    type private DarwinStatus =
        val mutable device: uint32
        val mutable mode: uint16
        val mutable links: uint16
        val mutable inode: uint64
        val mutable owner: uint32

    module private Native =
        [<DllImport("libc")>]
        extern uint32 geteuid()

        [<DllImport("libc", SetLastError = true)>]
        extern int statx(int directory, string path, int flags, uint32 mask, LinuxStatus& status)

        [<DllImport("libc", SetLastError = true)>]
        extern int lstat(string path, DarwinStatus& status)

        [<DllImport("libc", EntryPoint = "lstat$INODE64", SetLastError = true)>]
        extern int lstatInode64(string path, DarwinStatus& status)

    let private fileMode = UnixFileMode.UserRead ||| UnixFileMode.UserWrite
    let private directoryMode = fileMode ||| UnixFileMode.UserExecute

    let private inspect path =
        let code, owner, mode =
            if OperatingSystem.IsLinux() then
                let mutable status = Unchecked.defaultof<LinuxStatus>
                let code = Native.statx (-100, path, 0x100, 0x9u, &status)

                if code = 0 && status.mask &&& 0x9u <> 0x9u then
                    raise (IOException "Cannot verify backend discovery type and ownership.")

                code, status.owner, status.mode
            elif OperatingSystem.IsMacOS() then
                let mutable status = Unchecked.defaultof<DarwinStatus>

                let code =
                    if RuntimeInformation.ProcessArchitecture = Architecture.Arm64 then
                        Native.lstat (path, &status)
                    else
                        Native.lstatInode64 (path, &status)

                code, status.owner, status.mode
            else
                raise (PlatformNotSupportedException "Unix host discovery requires Linux or macOS.")

        if code = 0 then
            Some(owner, int mode &&& 0xF000, enum<UnixFileMode> (int mode &&& 0xFFF))
        elif Marshal.GetLastPInvokeError() = 2 then
            None
        else
            raise (IOException("Cannot inspect " + path, ComponentModel.Win32Exception(Marshal.GetLastPInvokeError())))

    let private requireOwner (owner, _, _) =
        check (owner = Native.geteuid ()) "Backend discovery must belong to the current user."

    let private requirePrivate expectedMode (_, _, mode as entry) =
        result {
            do! requireOwner entry
            do! check (mode = expectedMode) "Backend discovery permissions must allow only the current user."
        }

    let private requireKind expectedKind detail (_, kind, _) = check (kind = expectedKind) detail

    let private requireDirectory =
        requireKind 0x4000 "The application directory must be a directory and must not be a symbolic link."

    let private requireSocket =
        requireKind 0xC000 "The host socket path must be a Unix socket and must not be a symbolic link."

    let private attempt work =
        try
            work ()
        with
        | :? SocketException as error -> Error error.Message
        | :? IOException as error -> Error error.Message
        | :? UnauthorizedAccessException as error -> Error error.Message
        | :? ArgumentException as error -> Error error.Message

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

    let private checkedPath directory =
        result {
            let path = Path.Combine(directory, "host.sock")

            do!
                check
                    (Encoding.UTF8.GetByteCount path <= 104)
                    "The host socket path exceeds 104 UTF-8 bytes. Choose a shorter GALATEA_HOME."

            match inspect directory with
            | Some entry -> do! requireDirectory entry
            | None -> ()

            return path
        }

    let socketPath directory =
        attempt (fun () ->
            result {
                let! directory = directoryPath directory
                let! path = checkedPath directory

                match inspect path with
                | Some entry -> do! requireSocket entry
                | None -> ()

                return path
            })

    let private secureDirectory path =
        result {
            if (inspect path).IsNone then
                Directory.CreateDirectory(path, directoryMode) |> ignore

            let! entry = inspect path |> ofOption "The application directory does not exist."
            do! requireDirectory entry
            do! requireOwner entry

            File.SetUnixFileMode(path, directoryMode)

            return!
                inspect path
                |> ofOption "The application directory does not exist."
                |> Result.bind (requirePrivate directoryMode)
        }

    let supervisorBusy = "A host is already running for this application directory."

    /// The operating system releases the supervisor lock when its holder exits.
    let claimSupervisor directory =
        attempt (fun () ->
            result {
                let! directory = directoryPath directory
                do! secureDirectory directory
                let path = Path.Combine(directory, "supervisor.lock")

                match inspect path with
                | Some entry ->
                    do! requireKind 0x8000 "The supervisor lock must be a regular file." entry
                    do! requirePrivate fileMode entry
                | None -> ()

                let options =
                    FileStreamOptions(
                        Mode = FileMode.OpenOrCreate,
                        Access = FileAccess.ReadWrite,
                        Share = FileShare.None,
                        UnixCreateMode = fileMode
                    )

                return!
                    try
                        Ok(new FileStream(path, options) :> IDisposable)
                    with :? IOException ->
                        Error supervisorBusy
            })

    let supervisorLog directory =
        Path.Combine(directory, "supervisor.log")

    /// The caller holds the supervisor lock throughout preparation, listening, and cleanup.
    let prepareSocket directory =
        attempt (fun () ->
            result {
                let! directory = directoryPath directory
                let! path = checkedPath directory
                do! secureDirectory directory

                match inspect path with
                | Some entry ->
                    do! requireSocket entry
                    do! requireOwner entry
                    File.Delete path
                | None -> ()

                return path
            })

    let private privateSocket directory entry =
        result {
            let! parent = inspect directory |> ofOption "The application directory does not exist."
            do! requireDirectory parent
            do! requirePrivate directoryMode parent
            return! requirePrivate fileMode entry
        }

    let verifySocket directory path =
        attempt (fun () ->
            result {
                let! directory = directoryPath directory
                let! expected = checkedPath directory
                do! check (path = expected) "The host socket must be inside the application directory."

                match inspect path with
                | None -> return false
                | Some entry ->
                    do! requireSocket entry
                    do! privateSocket directory entry
                    return true
            })

    let listenerAbsent (error: SocketException) =
        error.SocketErrorCode = SocketError.ConnectionRefused
        || error.SocketErrorCode = SocketError.AddressNotAvailable
        || error.NativeErrorCode = 2 // ENOENT on Linux and macOS

    let running directory =
        attempt (fun () ->
            result {
                let! directory = directoryPath directory
                let! path = checkedPath directory

                match inspect path with
                | None -> return None
                | Some entry ->
                    do! requireSocket entry
                    do! requireOwner entry
                    let! parent = inspect directory |> ofOption "The application directory does not exist."
                    do! requirePrivate directoryMode parent

                    try
                        do
                            use socket =
                                new Socket(
                                    AddressFamily.Unix,
                                    SocketType.Stream,
                                    ProtocolType.Unspecified,
                                    Blocking = false
                                )

                            // The host sets permissions before Listen. A bound path alone can be seen during startup.
                            socket.Connect(UnixDomainSocketEndPoint path)

                        match inspect path with
                        | None -> return None
                        | Some current ->
                            do! requireSocket current
                            do! requirePrivate fileMode current
                            return Some path
                    with :? SocketException as error when listenerAbsent error ->
                        return None
            })
