namespace Galatea

open System
open System.ComponentModel
open System.IO
open System.Runtime.InteropServices
open System.Threading
open System.Threading.Tasks
open Microsoft.Win32.SafeHandles

/// Linux statx and Darwin stat64 expose the same file type and identity on both host platforms.
module internal UnixFileStatus =
    let symlinkLoopError = if OperatingSystem.IsMacOS() then 62 else 40

    [<Struct; StructLayout(LayoutKind.Sequential)>]
    type private ResourceLimit =
        val mutable current: uint64
        val mutable maximum: uint64

    [<DllImport("libc")>]
    extern int private getrlimit(int resource, ResourceLimit& limit)

    [<DllImport("libc", SetLastError = true)>]
    extern int private setrlimit(int resource, ResourceLimit& limit)

    let private openFileLimit =
        lazy
            (let darwin = OperatingSystem.IsMacOS()
             let nofile = if darwin then 8 else 7
             let mutable limit = ResourceLimit()

             if (darwin || OperatingSystem.IsLinux()) && getrlimit (nofile, &limit) = 0 then
                 let current = limit.current

                 // The kernel ceiling can be lower than the advertised hard limit.
                 let tryRaise target =
                     limit.current <- min limit.maximum target
                     limit.current <= current || setrlimit (nofile, &limit) = 0

                 if not (tryRaise 1048576UL || tryRaise 65536UL) then
                     tryRaise 10240UL |> ignore)

    let raiseOpenFileLimit () : unit = openFileLimit.Force()

    [<Struct; StructLayout(LayoutKind.Sequential, Size = 16)>]
    type private StatxTimestamp =
        val mutable seconds: int64
        val mutable nanoseconds: uint32

    [<Struct; StructLayout(LayoutKind.Sequential, Size = 96)>]
    type private StatxFieldsAfterInode =
        val mutable size: uint64
        val mutable blocks: uint64
        val mutable attributesMask: uint64
        val mutable accessed: StatxTimestamp
        val mutable birth: StatxTimestamp
        val mutable changed: StatxTimestamp
        val mutable modified: StatxTimestamp

    [<Struct; StructLayout(LayoutKind.Sequential, Size = 256)>]
    type private LinuxStatus =
        val mutable mask: uint32
        val mutable blockSize: uint32
        val mutable attributes: uint64
        val mutable links: uint32
        val mutable owner: uint32
        val mutable group: uint32
        val mutable mode: uint16
        val mutable spare: uint16
        val mutable inode: uint64
        val mutable other: StatxFieldsAfterInode
        val mutable major: uint32
        val mutable minor: uint32

    [<Struct; StructLayout(LayoutKind.Sequential)>]
    type private DarwinTimestamp =
        val mutable seconds: int64
        val mutable nanoseconds: int64

    [<Struct; StructLayout(LayoutKind.Sequential, Size = 256)>]
    type private DarwinStatus =
        val mutable device: uint32
        val mutable mode: uint16
        val mutable links: uint16
        val mutable inode: uint64
        val mutable owner: uint32
        val mutable group: uint32
        val mutable specialDevice: uint32
        val mutable accessed: DarwinTimestamp
        val mutable modified: DarwinTimestamp
        val mutable changed: DarwinTimestamp
        val mutable birth: DarwinTimestamp
        val mutable size: int64

    [<DllImport("libc", ExactSpelling = true, SetLastError = true)>]
    extern int private statx(
        int directory,
        [<MarshalAs(UnmanagedType.LPUTF8Str)>] string path,
        int flags,
        uint32 mask,
        LinuxStatus& status
    )

    [<DllImport("libc", SetLastError = true)>]
    extern int private fstat(int descriptor, DarwinStatus& status)

    [<DllImport("libc", EntryPoint = "fstat$INODE64", SetLastError = true)>]
    extern int private fstat64(int descriptor, DarwinStatus& status)

    [<DllImport("libc", ExactSpelling = true, SetLastError = true)>]
    extern int private fstatat(
        int parent,
        [<MarshalAs(UnmanagedType.LPUTF8Str)>] string name,
        DarwinStatus& status,
        int flags
    )

    [<DllImport("libc", EntryPoint = "fstatat$INODE64", ExactSpelling = true, SetLastError = true)>]
    extern int private fstatat64(
        int parent,
        [<MarshalAs(UnmanagedType.LPUTF8Str)>] string name,
        DarwinStatus& status,
        int flags
    )

    type FileStatus =
        {
            mode: uint16
            owner: uint32
            device: uint64
            inode: uint64
        }

    // An empty name inspects the open descriptor; executable lookup follows the leaf.
    let private readStatus parent name follow mask =
        let code, complete, status =
            if OperatingSystem.IsLinux() then
                let mutable status = Unchecked.defaultof<LinuxStatus>

                let flags =
                    if name = "" then 0x1000
                    elif follow then 0
                    else 0x100

                let code = statx (parent, name, flags, mask, &status)

                code,
                status.mask &&& mask = mask,
                {
                    mode = status.mode
                    owner = status.owner
                    inode = status.inode
                    device = (uint64 status.major <<< 32) ||| uint64 status.minor
                }
            elif OperatingSystem.IsMacOS() then
                let mutable status = Unchecked.defaultof<DarwinStatus>
                let arm = RuntimeInformation.ProcessArchitecture = Architecture.Arm64
                let flags = if follow then 0 else 0x20

                let code =
                    if name = "" then
                        if arm then
                            fstat (parent, &status)
                        else
                            fstat64 (parent, &status)
                    elif arm then
                        fstatat (parent, name, &status, flags)
                    else
                        fstatat64 (parent, name, &status, flags)

                code,
                true,
                {
                    mode = status.mode
                    owner = status.owner
                    inode = status.inode
                    device = uint64 status.device
                }

            else
                raise (PlatformNotSupportedException "Unix file status requires Linux or macOS.")

        if code <> 0 then Error(Some(Marshal.GetLastPInvokeError()))
        elif complete then Ok status
        else Error None

    let private checkedStatus missing parent name mask =
        match readStatus parent name false mask with
        | Ok status -> Some status
        | Error(Some error) when missing error -> None
        | Error(Some error) -> raise (IOException($"Cannot inspect '{name}'.", Win32Exception error))
        | Error None -> raise (IOException $"Cannot verify file status for '{name}'.")

    let private cwd () =
        if OperatingSystem.IsMacOS() then -2 else -100

    let statusAt parent name =
        checkedStatus (fun err -> err = 2 && name <> "") parent name 0x10bu

    let sameEntry (expected: FileStatus) (actual: FileStatus) =
        actual.device = expected.device && actual.inode = expected.inode

    let matchesAt parent name expected =
        statusAt parent name |> Option.exists (sameEntry expected)

    let pathStatus path = statusAt (cwd ()) path

    let tryExecutableMode path =
        readStatus (cwd ()) path true 0x3u |> Result.toOption |> Option.map _.mode

    let tryPathPermissions path =
        readStatus (cwd ()) path false 0xbu |> Result.toOption

    let private identity status =
        int status.mode &&& 0xf000, status.device, status.inode

    let private inspect parent path =
        checkedStatus (fun err -> err = 2 || err = 20) parent path 0x101u
        |> Option.map identity

    let entry path = inspect (cwd ()) path

    let descriptorType descriptor =
        match inspect descriptor "" with
        | Some(kind, _, _) -> kind
        | None -> raise (IOException "Cannot inspect the open file.")

    [<DllImport("libc", ExactSpelling = true, SetLastError = true)>]
    extern int openat(int parent, [<MarshalAs(UnmanagedType.LPUTF8Str)>] string name, int flags)

    [<DllImport("libc", ExactSpelling = true, SetLastError = true)>]
    extern int unlinkat(int parent, [<MarshalAs(UnmanagedType.LPUTF8Str)>] string name, int flags)

    // Darwin ARM64 places variadic arguments on the stack after the eight register slots.
    let private appleArm64 =
        OperatingSystem.IsMacOS()
        && RuntimeInformation.ProcessArchitecture = Architecture.Arm64

    [<DllImport("libc", EntryPoint = "open", ExactSpelling = true, SetLastError = true)>]
    extern int private openFixed([<MarshalAs(UnmanagedType.LPUTF8Str)>] string path, int flags, int mode)

    [<DllImport("libc", EntryPoint = "open", ExactSpelling = true, SetLastError = true)>]
    extern int private openArm64(
        [<MarshalAs(UnmanagedType.LPUTF8Str)>] string path,
        int flags,
        nativeint x2,
        nativeint x3,
        nativeint x4,
        nativeint x5,
        nativeint x6,
        nativeint x7,
        nativeint mode
    )

    let openCreate path flags (mode: int) =
        if appleArm64 then
            openArm64 (path, flags, 0n, 0n, 0n, 0n, 0n, 0n, nativeint mode)
        else
            openFixed (path, flags, mode)

    [<DllImport("libc", EntryPoint = "openat", ExactSpelling = true, SetLastError = true)>]
    extern int private openAtFixed(int parent, [<MarshalAs(UnmanagedType.LPUTF8Str)>] string name, int flags, int mode)

    [<DllImport("libc", EntryPoint = "openat", ExactSpelling = true, SetLastError = true)>]
    extern int private openAtArm64(
        int parent,
        [<MarshalAs(UnmanagedType.LPUTF8Str)>] string name,
        int flags,
        nativeint x3,
        nativeint x4,
        nativeint x5,
        nativeint x6,
        nativeint x7,
        nativeint mode
    )

    let openAtCreate parent name flags (mode: int) =
        if appleArm64 then
            openAtArm64 (parent, name, flags, 0n, 0n, 0n, 0n, 0n, nativeint mode)
        else
            openAtFixed (parent, name, flags, mode)

    [<DllImport("libc", EntryPoint = "fcntl", ExactSpelling = true, SetLastError = true)>]
    extern int private fcntlFixed(int fd, int command, int argument)

    [<DllImport("libc", EntryPoint = "fcntl", ExactSpelling = true, SetLastError = true)>]
    extern int private fcntlArm64(
        int fd,
        int command,
        nativeint x2,
        nativeint x3,
        nativeint x4,
        nativeint x5,
        nativeint x6,
        nativeint x7,
        nativeint argument
    )

    let private fcntl fd command (argument: int) =
        if appleArm64 then
            fcntlArm64 (fd, command, 0n, 0n, 0n, 0n, 0n, 0n, nativeint argument)
        else
            fcntlFixed (fd, command, argument)

    [<DllImport("libc", SetLastError = true)>]
    extern int private flock(SafeFileHandle descriptor, int operation)

    [<DllImport("libc", ExactSpelling = true, SetLastError = true)>]
    extern int mkdir([<MarshalAs(UnmanagedType.LPUTF8Str)>] string path, uint32 mode)

    let createPrivateDirectory path =
        if mkdir (path, 0o700u) <> 0 then
            raise (IOException($"Cannot create directory '{path}'.", Win32Exception(Marshal.GetLastPInvokeError())))

    type OpenFlags =
        {
            writeOnly: int
            create: int
            exclusive: int
            nonBlock: int
            noFollow: int
            directory: int
            closeOnExec: int
            search: int
        }

        member this.readOnly refuseLink =
            this.nonBlock ||| this.closeOnExec ||| (if refuseLink then this.noFollow else 0)

        member this.openDirectory = this.directory ||| this.closeOnExec

    let openFlags () =
        if OperatingSystem.IsMacOS() then
            {
                writeOnly = 1
                create = 0x200
                exclusive = 0x800
                nonBlock = 0x4
                noFollow = 0x100
                directory = 0x100000
                closeOnExec = 0x1000000
                search = 0x40000000
            }
        elif OperatingSystem.IsLinux() then
            let noFollow, directory =
                match RuntimeInformation.ProcessArchitecture with
                | Architecture.Arm64
                | Architecture.Arm -> 0x8000, 0x4000
                | Architecture.X64
                | Architecture.X86 -> 0x20000, 0x10000
                | _ -> raise (PlatformNotSupportedException "unsupported Linux file-open flags")

            {
                writeOnly = 1
                create = 0x40
                exclusive = 0x80
                nonBlock = 0x800
                noFollow = noFollow
                directory = directory
                closeOnExec = 0x80000
                search = 0x200000
            }
        else
            raise (PlatformNotSupportedException "bounded non-blocking file input is unsupported on this OS")

    let statusFlags fd = fcntl fd 3 0 // F_GETFL

    let setNonBlocking fd enabled =
        let current = statusFlags fd

        if current < 0 then
            -1
        else
            let flag = (openFlags ()).nonBlock
            let updated = if enabled then current ||| flag else current &&& ~~~flag
            if updated = current then 0 else fcntl fd 4 updated // F_SETFL

    let withDescriptor (handle: SafeFileHandle) action =
        let mutable added = false

        try
            handle.DangerousAddRef(&added)
            action (int (handle.DangerousGetHandle()))
        finally
            if added then
                handle.DangerousRelease()

    let statusHandle handle =
        withDescriptor handle (fun fd -> statusAt fd "")

    let handleType handle = withDescriptor handle descriptorType

    let tryOpenAt parent name relative =
        let fd = openat (parent, name, (openFlags ()).readOnly true)

        if fd >= 0 then
            Some(new SafeFileHandle(nativeint fd, true))
        else
            match Marshal.GetLastPInvokeError() with
            | 2 -> None
            | error -> raise (IOException($"Cannot open '{relative}': {(Win32Exception error).Message}"))

    let createPrivateFile (path: string) =
        let options =
            FileStreamOptions(
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                UnixCreateMode = enum<UnixFileMode> 0o600
            )

        new FileStream(path, options)

    let deleteTemp path =
        try
            File.Delete path
        with
        | :? IOException
        | :? UnauthorizedAccessException -> ()

    let atomicWrite (path: string) strictFsync write =
        let temp =
            Path.Combine(Path.GetDirectoryName path |> nonNull, Path.GetRandomFileName())

        use stream = createPrivateFile temp

        try
            write stream
            stream.Flush strictFsync
            File.Move(temp, path, true)
        with _ ->
            deleteTemp temp
            reraise ()

    let readBounded (stream: FileStream) maxBytes =
        let length = stream.Length

        if length > int64 maxBytes then
            raise (InvalidDataException $"File exceeds {maxBytes} bytes.")

        let bytes = Array.zeroCreate<byte>(int length)
        stream.ReadExactly bytes
        bytes

    [<DllImport("libc", ExactSpelling = true)>]
    extern uint32 geteuid()

    let isOwnedFile privateMode handle =
        match statusHandle handle with
        | Some s when s.owner = geteuid () && int s.mode &&& 0xf000 = 0x8000 ->
            if privateMode then
                int s.mode &&& 0o7777 = 0o600
            else
                int s.mode &&& 0o022 = 0
        | _ -> false

    let readOwned (path: string) limit privateMode =
        if path.Contains '\000' then
            invalidArg "path" "Invalid file name."

        tryOpenAt (cwd ()) path path
        |> Option.map (fun handle ->
            use file = handle

            if not (isOwnedFile privateMode file) then
                raise (UnauthorizedAccessException $"Expected a user-owned regular file at {path}.")

            use stream = new FileStream(file, FileAccess.Read)
            readBounded stream limit)

    [<DllImport("libc", SetLastError = true)>]
    extern nativeint private fdopendir(int fd)

    [<DllImport("libc", EntryPoint = "fdopendir$INODE64", SetLastError = true)>]
    extern nativeint private darwinFdOpenDir64(int fd)

    [<DllImport("libc", SetLastError = true)>]
    extern int private closedir(nativeint dir)

    [<DllImport("libc", EntryPoint = "readdir64", SetLastError = true)>]
    extern nativeint private linuxReadDir(nativeint dir)

    [<DllImport("libc", EntryPoint = "readdir", SetLastError = true)>]
    extern nativeint private darwinReadDir(nativeint dir)

    [<DllImport("libc", EntryPoint = "readdir$INODE64", SetLastError = true)>]
    extern nativeint private darwinReadDir64(nativeint dir)

    let existsName parent relative predicate =
        let failure (code: int) =
            IOException($"Cannot enumerate '%s{relative}': %s{(Win32Exception code).Message}")

        use handle =
            tryOpenAt parent "." relative
            |> Option.defaultWith (fun () -> raise (failure 2))

        let openDirectory =
            if
                OperatingSystem.IsMacOS()
                && RuntimeInformation.ProcessArchitecture = Architecture.X64
            then
                darwinFdOpenDir64
            else
                fdopendir

        let dir = withDescriptor handle openDirectory

        if dir = 0n then
            raise (failure (Marshal.GetLastPInvokeError()))

        handle.SetHandleAsInvalid()

        try
            // The d_name offset in Linux dirent64 is 19 and in Darwin dirent64 it is 21.
            let next, offset =
                if OperatingSystem.IsLinux() then
                    linuxReadDir, 19
                elif RuntimeInformation.ProcessArchitecture = Architecture.Arm64 then
                    darwinReadDir, 21
                else
                    darwinReadDir64, 21

            let mutable reading = true
            let mutable found = false

            while reading && not found do
                let row = next dir

                if row = 0n then
                    let code = Marshal.GetLastPInvokeError()

                    if code <> 0 then
                        raise (failure code)

                    reading <- false
                else
                    let name = Marshal.PtrToStringUTF8(row + nativeint offset) |> nonNull

                    if name <> "." && name <> ".." then
                        found <- predicate name

            found
        finally
            closedir dir |> ignore

    let eachName parent relative action =
        existsName parent relative (fun name ->
            action name
            false)
        |> ignore

    let failIo operation (code: int) =
        let error = Win32Exception code
        let message = $"Cannot {operation}: {error.Message}"

        if code = 13 || code = 1 then
            raise (UnauthorizedAccessException(message, error))

        raise (IOException(message, error))

    let checkOpenDescriptor fd =
        if fd < 0 then
            failIo "open file" (Marshal.GetLastPInvokeError())

        fd

    [<DllImport("libc", ExactSpelling = true, SetLastError = true)>]
    extern int private fchmod(int fd, uint32 mode)

    let restoreOwnerPermissions fd =
        if fchmod (fd, 0o700u) <> 0 then
            failIo "restore directory owner permissions" (Marshal.GetLastPInvokeError())

    [<DllImport("libc", ExactSpelling = true, SetLastError = true)>]
    extern int private fchmodat(int parent, [<MarshalAs(UnmanagedType.LPUTF8Str)>] string name, uint32 mode, int flags)

    [<DllImport("libc", ExactSpelling = true, SetLastError = true)>]
    extern int private chmod([<MarshalAs(UnmanagedType.LPUTF8Str)>] string path, uint32 mode)

    // O_RDONLY needs read permission. Pin an unreadable directory without following
    // links before changing its mode so a replaced entry cannot redirect chmod.
    let restoreUnreadableDirectoryAt parent name =
        if OperatingSystem.IsMacOS() then
            if fchmodat (parent, name, 0o700u, 0x20) <> 0 then // AT_SYMLINK_NOFOLLOW
                failIo "restore directory owner permissions" (Marshal.GetLastPInvokeError())
        elif OperatingSystem.IsLinux() then
            let flags = openFlags ()

            let fd =
                openat (parent, name, flags.search ||| flags.noFollow ||| flags.openDirectory)
                |> checkOpenDescriptor

            use folder = new SafeFileHandle(nativeint fd, true)

            withDescriptor folder (fun pinned ->
                if descriptorType pinned <> 0x4000 then
                    raise (IOException "Expected a directory.")

                if chmod ($"/proc/self/fd/{pinned}", 0o700u) <> 0 then
                    failIo "restore directory owner permissions" (Marshal.GetLastPInvokeError()))
        else
            raise (PlatformNotSupportedException "Cannot restore directory permissions on this OS.")

    [<DllImport("libc", SetLastError = true)>]
    extern int private fsync(int fd)

    let sync fd =
        if fsync fd <> 0 then
            failIo "sync directory" (Marshal.GetLastPInvokeError())

    let withSyncDirectory directory action =
        let fd = openat (cwd (), directory, (openFlags ()).openDirectory)

        if fd < 0 then
            failIo "open directory" (Marshal.GetLastPInvokeError())

        use handle = new SafeFileHandle(nativeint fd, true)
        withDescriptor handle action

    let syncDirectory directory = withSyncDirectory directory sync

    type StoreLockMode =
        | Shared = 1 // LOCK_SH
        | Exclusive = 2 // LOCK_EX

    let private wouldBlock = if OperatingSystem.IsMacOS() then 35 else 11

    // Unlock the open file description before closing so a concurrent child between fork() and execve()
    // cannot keep the flock held after the parent releases it.
    let private releaseLock (handle: SafeFileHandle) =
        try
            if not handle.IsInvalid && not handle.IsClosed then
                flock (handle, 8 (* LOCK_UN *) ) |> ignore
        finally
            handle.Dispose()

    [<Sealed; NoEquality; NoComparison>]
    type LockLease(handle: SafeFileHandle) =
        member _.Handle = handle

        interface IDisposable with
            member _.Dispose() = releaseLock handle

    let tryExclusiveLock (lease: LockLease) =
        if flock (lease.Handle, int StoreLockMode.Exclusive ||| 4 (* LOCK_NB *) ) = 0 then
            true
        else
            match Marshal.GetLastPInvokeError() with
            | errno when errno = wouldBlock -> false
            | errno -> failIo "lock directory" errno

    [<RequireQualifiedAccess; NoEquality; NoComparison>]
    type FileLockError =
        | Busy of IOException
        | SymbolicLink of IOException
        | Directory of IOException
        | Failed of IOException

    let lockException =
        function
        | FileLockError.Busy error
        | FileLockError.SymbolicLink error
        | FileLockError.Directory error
        | FileLockError.Failed error -> error

    let private openError name (code: int) =
        let failure = IOException($"Cannot open {name}.", Win32Exception code)

        if code = symlinkLoopError then
            FileLockError.SymbolicLink failure
        else
            FileLockError.Failed failure

    let private lockHandle name (mode: StoreLockMode) (handle: SafeFileHandle) validate =
        let lease = new LockLease(handle)
        let mutable transferred = false

        try
            try
                let kind = handleType handle

                if kind <> 0x8000 then
                    let failure = IOException $"Expected a regular {name} file."

                    Error(
                        if kind = 0x4000 then
                            FileLockError.Directory failure
                        else
                            FileLockError.Failed failure
                    )
                elif flock (handle, int mode ||| 4 (* LOCK_NB *) ) <> 0 then
                    let errno = Marshal.GetLastPInvokeError()
                    let failure = IOException($"Cannot acquire {name}.", Win32Exception errno)

                    Error(
                        if errno = wouldBlock then
                            FileLockError.Busy failure
                        else
                            FileLockError.Failed failure
                    )
                elif not (validate handle) then
                    Error(FileLockError.Failed(IOException $"The {name} file changed while opening it."))
                else
                    transferred <- true
                    Ok lease
            with :? IOException as failure ->
                Error(FileLockError.Failed failure)
        finally
            if not transferred then
                (lease :> IDisposable).Dispose()

    let matchesEntry handle path =
        withDescriptor handle (fun fd -> inspect fd "" = entry path)

    let private claimLock (path: string) mode createNew =
        let name = Path.GetFileName path
        let validate handle = matchesEntry handle path
        let flags = openFlags ()

        let fd =
            openCreate path (flags.closeOnExec ||| flags.create ||| flags.exclusive ||| flags.noFollow) 0o600

        if fd >= 0 then
            lockHandle name mode (new SafeFileHandle(nativeint fd, true)) validate
        else
            match Marshal.GetLastPInvokeError() with
            | 17 when not createNew ->
                let existing = openat (cwd (), path, (openFlags ()).readOnly true)

                if existing >= 0 then
                    lockHandle name mode (new SafeFileHandle(nativeint existing, true)) validate
                else
                    match Marshal.GetLastPInvokeError() with
                    | 2 -> Error(FileLockError.Failed(IOException $"The {name} file disappeared while opening it."))
                    | errno -> Error(openError name errno)
            | errno -> Error(openError name errno)

    let tryAcquireLock path =
        claimLock path StoreLockMode.Exclusive false

    let acquireLockAsync path (retryDelay: TimeSpan) (cancellation: CancellationToken) =
        task {
            cancellation.ThrowIfCancellationRequested()
            let mutable result = tryAcquireLock path

            let isBusy =
                function
                | Error(FileLockError.Busy _) -> true
                | _ -> false

            while isBusy result do
                do! Task.Delay(retryDelay, cancellation)
                cancellation.ThrowIfCancellationRequested()
                result <- tryAcquireLock path

            return result
        }

    let openLock path mode createNew =
        claimLock path mode createNew |> Result.defaultWith (lockException >> raise)
