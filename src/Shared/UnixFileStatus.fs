namespace Galatea

open System
open System.ComponentModel
open System.IO
open System.Runtime.InteropServices
open Microsoft.Win32.SafeHandles

/// Linux statx and Darwin stat64 expose the same file type and identity on both host platforms.
module internal UnixFileStatus =
    [<Struct; StructLayout(LayoutKind.Sequential, Size = 96)>]
    type private StatxFieldsAfterInode =
        val mutable size: uint64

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

    [<Struct; StructLayout(LayoutKind.Sequential, Size = 256)>]
    type private DarwinStatus =
        val mutable device: uint32
        val mutable mode: uint16
        val mutable links: uint16
        val mutable inode: uint64

    [<DllImport("libc", SetLastError = true)>]
    extern int private statx(int directory, string path, int flags, uint32 mask, LinuxStatus& status)

    [<DllImport("libc", SetLastError = true)>]
    extern int private fstat(int descriptor, DarwinStatus& status)

    [<DllImport("libc", EntryPoint = "fstat$INODE64", SetLastError = true)>]
    extern int private fstat64(int descriptor, DarwinStatus& status)

    [<DllImport("libc", SetLastError = true)>]
    extern int private lstat(string path, DarwinStatus& status)

    [<DllImport("libc", EntryPoint = "lstat$INODE64", SetLastError = true)>]
    extern int private lstat64(string path, DarwinStatus& status)

    let private inspect descriptor path =
        let code, mode, device, inode =
            if OperatingSystem.IsLinux() then
                let mutable status = Unchecked.defaultof<LinuxStatus>
                let flags = if path = "" then 0x1000 else 0x100
                let code = statx (descriptor, path, flags, 0x101u, &status)

                if code = 0 && status.mask &&& 0x101u <> 0x101u then
                    raise (IOException $"Cannot verify file identity for '%s{path}'.")

                code, status.mode, (uint64 status.major <<< 32) ||| uint64 status.minor, status.inode
            else
                let mutable status = Unchecked.defaultof<DarwinStatus>
                let arm = RuntimeInformation.ProcessArchitecture = Architecture.Arm64

                let code =
                    if path = "" then
                        if arm then
                            fstat (descriptor, &status)
                        else
                            fstat64 (descriptor, &status)
                    elif arm then
                        lstat (path, &status)
                    else
                        lstat64 (path, &status)

                code, status.mode, uint64 status.device, status.inode

        if code = 0 then
            Some(int mode &&& 0xF000, device, inode)
        else
            match Marshal.GetLastPInvokeError() with
            | 2
            | 20 -> None
            | error -> raise (IOException($"Cannot inspect '%s{path}'.", Win32Exception error))

    let entry path = inspect -100 path

    let descriptorType descriptor =
        match inspect descriptor "" with
        | Some(kind, _, _) -> kind
        | None -> raise (IOException "Cannot inspect the open file.")

    [<DllImport("libc", SetLastError = true)>]
    extern int private openat(int parent, string name, int flags)

    [<DllImport("libc", SetLastError = true)>]
    extern int private flock(int descriptor, int operation)

    [<DllImport("libc", SetLastError = true)>]
    extern int private mkdir(string path, uint32 mode)

    let createPrivateDirectory path =
        if mkdir (path, 0o700u) <> 0 then
            raise (IOException($"Cannot create directory '{path}'.", Win32Exception(Marshal.GetLastPInvokeError())))

    let private flags =
        // O_RDONLY | O_NOFOLLOW | O_NONBLOCK | O_CLOEXEC
        if OperatingSystem.IsMacOS() then
            0x100 ||| 0x4 ||| 0x1000000
        else
            let noFollow =
                match RuntimeInformation.ProcessArchitecture with
                | Architecture.Arm
                | Architecture.Arm64 -> 0x8000
                | Architecture.X86
                | Architecture.X64 -> 0x20000
                | _ -> raise (PlatformNotSupportedException "Unsupported Linux open flags.")

            noFollow ||| 0x800 ||| 0x80000


    let descriptor (handle: SafeFileHandle) = int (handle.DangerousGetHandle())

    let tryOpenAt parent name relative =
        let fd = openat (parent, name, flags)

        if fd >= 0 then
            Some(new SafeFileHandle(nativeint fd, true))
        else
            match Marshal.GetLastPInvokeError() with
            | 2 -> None
            | error -> raise (IOException($"Cannot open '{relative}': {(Win32Exception error).Message}"))

    type StoreLockMode =
        | Shared = 1 // LOCK_SH
        | Exclusive = 2 // LOCK_EX

    let private lockStoreHandle (mode: StoreLockMode) (handle: SafeFileHandle) =
        try
            let fd = descriptor handle

            if descriptorType fd <> 0x8000 then
                raise (IOException "Expected a regular store.lock file.")

            if flock (fd, int mode ||| 4 (* LOCK_NB *) ) <> 0 then
                raise (IOException("Cannot acquire store.lock.", Win32Exception(Marshal.GetLastPInvokeError())))

            handle
        with _ ->
            handle.Dispose()
            reraise ()

    let tryStoreLock parent path mode =
        tryOpenAt parent path "store.lock" |> Option.map (lockStoreHandle mode)

    // The runtime shim supplies open(2)'s variadic mode argument on both Darwin and Linux.
    [<DllImport("System.Native", SetLastError = true)>]
    extern nativeint private SystemNative_Open(string path, int flags, int mode)

    let matchesEntry handle path =
        inspect (descriptor handle) "" = entry path

    let openStoreLock path mode createNew =
        // PAL_O_RDONLY | PAL_O_CLOEXEC | PAL_O_CREAT | PAL_O_EXCL | PAL_O_NOFOLLOW
        let fd = SystemNative_Open(path, 0x10 ||| 0x20 ||| 0x40 ||| 0x200, 0o600)

        let handle =
            if fd <> -1n then
                lockStoreHandle mode (new SafeFileHandle(fd, true))
            else
                match Marshal.GetLastPInvokeError() with
                | 17 when not createNew ->
                    tryStoreLock -1 path mode
                    |> Option.defaultWith (fun () ->
                        raise (IOException "The store.lock file disappeared while opening the store."))
                | error -> raise (IOException("Cannot open store.lock.", Win32Exception error))

        try
            if not (matchesEntry handle path) then
                raise (IOException "The store.lock file changed while opening the store.")

            handle
        with _ ->
            handle.Dispose()
            reraise ()
