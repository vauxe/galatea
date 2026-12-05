namespace Galatea

open System
open System.ComponentModel
open System.IO
open System.Runtime.InteropServices
open Microsoft.Win32.SafeHandles

/// Linux statx and Darwin stat64 expose the same file type and identity on both host platforms.
module internal UnixFileStatus =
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

    [<DllImport("libc", SetLastError = true)>]
    extern int private statx(int directory, string path, int flags, uint32 mask, LinuxStatus& status)

    [<DllImport("libc", SetLastError = true)>]
    extern int private fstat(int descriptor, DarwinStatus& status)

    [<DllImport("libc", EntryPoint = "fstat$INODE64", SetLastError = true)>]
    extern int private fstat64(int descriptor, DarwinStatus& status)

    [<DllImport("libc", SetLastError = true)>]
    extern int private fstatat(int parent, string name, DarwinStatus& status, int flags)

    [<DllImport("libc", EntryPoint = "fstatat$INODE64", SetLastError = true)>]
    extern int private fstatat64(int parent, string name, DarwinStatus& status, int flags)

    type FileStatus =
        {
            mode: uint16
            owner: uint32
            device: uint64
            inode: uint64
            size: uint64
            modified: struct (int64 * int64)
            changed: struct (int64 * int64)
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
                    size = status.other.size
                    modified = struct (status.other.modified.seconds, int64 status.other.modified.nanoseconds)
                    changed = struct (status.other.changed.seconds, int64 status.other.changed.nanoseconds)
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
                    size = uint64 status.size
                    modified = struct (status.modified.seconds, status.modified.nanoseconds)
                    changed = struct (status.changed.seconds, status.changed.nanoseconds)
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

    // Request SIZE, MTIME, and CTIME in addition to the regular identity fields.
    let revisionAt parent name =
        checkedStatus (fun err -> err = 2 && name <> "") parent name 0x3cbu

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

    [<DllImport("libc", SetLastError = true)>]
    extern int openat(int parent, string name, int flags)

    [<DllImport("libc", SetLastError = true)>]
    extern int private flock(int descriptor, int operation)

    [<DllImport("libc", SetLastError = true)>]
    extern int mkdir(string path, uint32 mode)

    let createPrivateDirectory path =
        if mkdir (path, 0o700u) <> 0 then
            raise (IOException($"Cannot create directory '{path}'.", Win32Exception(Marshal.GetLastPInvokeError())))

    type OpenFlags =
        {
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
                nonBlock = 0x800
                noFollow = noFollow
                directory = directory
                closeOnExec = 0x80000
                search = 0x200000
            }
        else
            raise (PlatformNotSupportedException "bounded non-blocking file input is unsupported on this OS")

    let descriptor (handle: SafeFileHandle) = int (handle.DangerousGetHandle())

    let tryOpenAt parent name relative =
        let fd = openat (parent, name, (openFlags ()).readOnly true)

        if fd >= 0 then
            Some(new SafeFileHandle(nativeint fd, true))
        else
            match Marshal.GetLastPInvokeError() with
            | 2 -> None
            | error -> raise (IOException($"Cannot open '{relative}': {(Win32Exception error).Message}"))

    let failIo operation (code: int) =
        let error = Win32Exception code
        let message = $"Cannot {operation}: {error.Message}"

        if code = 13 || code = 1 then
            raise (UnauthorizedAccessException(message, error))

        raise (IOException(message, error))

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
        action (descriptor handle)

    let syncDirectory directory = withSyncDirectory directory sync

    type StoreLockMode =
        | Shared = 1 // LOCK_SH
        | Exclusive = 2 // LOCK_EX

    let private lockHandle name (mode: StoreLockMode) (handle: SafeFileHandle) =
        try
            let fd = descriptor handle

            if descriptorType fd <> 0x8000 then
                raise (IOException $"Expected a regular {name} file.")

            if flock (fd, int mode ||| 4 (* LOCK_NB *) ) <> 0 then
                raise (IOException($"Cannot acquire {name}.", Win32Exception(Marshal.GetLastPInvokeError())))

            handle
        with _ ->
            handle.Dispose()
            reraise ()

    let tryLock parent path mode =
        tryOpenAt parent path path
        |> Option.map (lockHandle (Path.GetFileName path) mode)

    // The runtime shim supplies open(2)'s variadic mode argument on both Darwin and Linux.
    [<DllImport("System.Native", SetLastError = true)>]
    extern nativeint private SystemNative_Open(string path, int flags, int mode)

    let matchesEntry handle path =
        inspect (descriptor handle) "" = entry path

    let openLock path mode createNew =
        let name = Path.GetFileName(path: string)
        // PAL_O_RDONLY | PAL_O_CLOEXEC | PAL_O_CREAT | PAL_O_EXCL | PAL_O_NOFOLLOW
        let fd = SystemNative_Open(path, 0x10 ||| 0x20 ||| 0x40 ||| 0x200, 0o600)

        let handle =
            if fd <> -1n then
                lockHandle name mode (new SafeFileHandle(fd, true))
            else
                match Marshal.GetLastPInvokeError() with
                | 17 when not createNew ->
                    tryLock -1 path mode
                    |> Option.defaultWith (fun () ->
                        raise (IOException $"The {name} file disappeared while opening it."))
                | error -> raise (IOException($"Cannot open {name}.", Win32Exception error))

        try
            if not (matchesEntry handle path) then
                raise (IOException $"The {name} file changed while opening it.")

            handle
        with _ ->
            handle.Dispose()
            reraise ()
