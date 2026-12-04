namespace Galatea.App.Transport

open System
open System.IO
open System.Net.Sockets
open System.Text
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow

module internal BackendDiscovery =
    let private fileMode = UnixFileMode.UserRead ||| UnixFileMode.UserWrite
    let private directoryMode = fileMode ||| UnixFileMode.UserExecute

    let private inspect path =
        Galatea.UnixFileStatus.pathStatus path
        |> Option.map (fun s -> s.owner, int s.mode &&& 0xf000, enum<UnixFileMode>(int s.mode &&& 0xfff), s.inode)

    let private requireOwner (owner, _, _, _) =
        check (owner = HostFilePath.geteuid ()) "Backend discovery must belong to the current user."

    let private requirePrivate expectedMode (_, _, mode, _ as entry) =
        result {
            do! requireOwner entry
            do! check (mode = expectedMode) "Backend discovery permissions must allow only the current user."
        }

    let private requireKind expectedKind detail (_, kind, _, _) = check (kind = expectedKind) detail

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
                | None -> ()

                return path
            })

    let prepareSocketStaging (path: string) =
        attempt (fun () ->
            result {
                // The staging name fits wherever host.sock fits.
                let staging = Path.Combine(Path.GetDirectoryName path |> nonNull, ".host.tmp")

                match inspect staging with
                | Some entry ->
                    do! requireSocket entry
                    do! requireOwner entry
                    File.Delete staging
                | None -> ()

                return staging
            })

    let private privateSocket directory entry =
        result {
            let! parent =
                inspect directory |> ofOption "The application directory does not exist."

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
                | None -> return None
                | Some((_, _, _, inode) as entry) ->
                    do! requireSocket entry
                    do! privateSocket directory entry
                    return Some(struct (inode, File.GetLastWriteTimeUtc path))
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

                    let! parent =
                        inspect directory |> ofOption "The application directory does not exist."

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

                        match inspect path with
                        | None -> return None
                        | Some current ->
                            do! requireSocket current
                            do! requirePrivate fileMode current
                            return Some path
                    with :? SocketException as error when listenerAbsent error ->
                        return None
            })
