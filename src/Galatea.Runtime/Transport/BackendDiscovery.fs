namespace Galatea.App.Transport

open System
open System.ComponentModel
open System.IO
open System.Net.Sockets
open System.Runtime.InteropServices
open System.Text
open Microsoft.Win32.SafeHandles
open Galatea.UnixFileStatus
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow

module internal BackendDiscovery =
    let private fileMode = UnixFileMode.UserRead ||| UnixFileMode.UserWrite
    let private directoryMode = fileMode ||| UnixFileMode.UserExecute

    let private requireOwner (entry: FileStatus) =
        check (entry.owner = HostFilePath.geteuid ()) "Backend discovery must belong to the current user."

    let private requirePrivate expectedMode entry =
        result {
            do! requireOwner entry

            do!
                check
                    ((int entry.mode &&& 0xfff) = int (expectedMode: UnixFileMode))
                    "Backend discovery permissions must allow only the current user."
        }

    let private requireKind expectedKind detail (entry: FileStatus) =
        check ((int entry.mode &&& 0xf000) = expectedKind) detail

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

            match pathStatus directory with
            | Some entry -> do! requireDirectory entry
            | None -> ()

            return path
        }

    let private secureDirectory path =
        result {
            if (pathStatus path).IsNone then
                Directory.CreateDirectory(path, directoryMode) |> ignore

            let! entry = pathStatus path |> ofOption "The application directory does not exist."
            do! requireDirectory entry
            do! requireOwner entry

            File.SetUnixFileMode(path, directoryMode)

            return!
                pathStatus path
                |> ofOption "The application directory does not exist."
                |> Result.bind (requirePrivate directoryMode)
        }

    let supervisorBusy = "A host is already running for this application directory."
    let private supervisorLock = "supervisor.lock"

    /// The operating system releases the supervisor lock when its holder exits.
    let claimSupervisor directory =
        attempt (fun () ->
            result {
                let! directory = directoryPath directory
                do! secureDirectory directory
                let path = Path.Combine(directory, supervisorLock)

                match pathStatus path with
                | Some entry ->
                    do! requireKind 0x8000 "The supervisor lock must be a regular file." entry
                    do! requirePrivate fileMode entry
                | None -> ()

                match tryAcquireLock path with
                | Ok held -> return held :> IDisposable
                | Error(FileLockError.Busy _) -> return! Error supervisorBusy
                | Error error -> return! Error((lockException error).Message)
            })

    let inspectWithoutSupervisor directory action =
        attempt (fun () ->
            result {
                let! path = directoryPath directory
                let flags = openFlags ()
                let fd = openat (-1, path, flags.openDirectory ||| flags.noFollow)

                if fd < 0 then
                    failIo "open the application directory" (Marshal.GetLastPInvokeError())

                use root = new SafeFileHandle(nativeint fd, true)
                let! entry = statusHandle root |> ofOption "Cannot verify the application directory."
                do! requireOwner entry

                return!
                    withDescriptor root (fun parent ->
                        result {
                            let existing =
                                try
                                    Ok(tryLock parent supervisorLock StoreLockMode.Exclusive)
                                with :? IOException as error ->
                                    let wouldBlock = if OperatingSystem.IsMacOS() then 35 else 11

                                    match error.InnerException with
                                    | :? Win32Exception as native when native.NativeErrorCode = wouldBlock ->
                                        Error supervisorBusy
                                    | _ -> reraise ()

                            let! existing = existing

                            match existing with
                            | None ->
                                let inspected = action ()

                                do!
                                    check
                                        (statusAt parent supervisorLock).IsNone
                                        "A host opened the application directory during inspection."

                                return! inspected
                            | Some held ->
                                use held = held
                                let! entry = statusHandle held |> ofOption "Cannot verify the supervisor lock."
                                do! requirePrivate fileMode entry
                                return! action ()
                        })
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

                match pathStatus path with
                | Some entry ->
                    do! requireSocket entry
                    do! requireOwner entry
                | None -> ()

                return path
            })

    let prepareSocketStaging (path: string) =
        attempt (fun () ->
            result {
                // The staging name fits wherever host.sock fits.
                let staging = Path.Combine(Path.GetDirectoryName path |> nonNull, ".host.tmp")

                match pathStatus staging with
                | Some entry ->
                    do! requireSocket entry
                    do! requireOwner entry
                    File.Delete staging
                | None -> ()

                return staging
            })

    let private socketEntry directory =
        result {
            let! directory = directoryPath directory
            let! path = checkedPath directory

            match pathStatus path with
            | None -> return directory, path, None
            | Some entry ->
                do! requireSocket entry
                return directory, path, Some entry
        }

    let validateAttachmentPath directory =
        attempt (fun () -> socketEntry directory |> Result.map ignore)

    let attachmentPath directory =
        attempt (fun () ->
            result {
                let! directory, path, socket = socketEntry directory

                match socket with
                | None -> return None
                | Some entry ->
                    let! parent =
                        pathStatus directory |> ofOption "The application directory does not exist."

                    do! requireDirectory parent
                    do! requirePrivate directoryMode parent
                    do! requirePrivate fileMode entry
                    return Some path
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

                match pathStatus path with
                | None -> return None
                | Some entry ->
                    do! requireSocket entry
                    do! requireOwner entry

                    let! parent =
                        pathStatus directory |> ofOption "The application directory does not exist."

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

                            socket.Connect(UnixDomainSocketEndPoint path)

                        match pathStatus path with
                        | None -> return None
                        | Some current ->
                            do! requireSocket current
                            do! requirePrivate fileMode current
                            return Some path
                    with :? SocketException as error when listenerAbsent error ->
                        return None
            })
