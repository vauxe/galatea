namespace Galatea.App.Common

open System
open System.IO
open System.Runtime.InteropServices

/// Path and file identity checks shared by host boundaries.
module internal HostFilePath =

    [<Struct; StructLayout(LayoutKind.Sequential, Size = 96)>]
    type StatxFieldsAfterInode =
        val mutable size: uint64

    // statx writes the entire 256-byte structure, including the fields after mode.
    [<Struct; StructLayout(LayoutKind.Sequential, Size = 256)>]
    type LinuxStatus =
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
        val mutable deviceMajor: uint32
        val mutable deviceMinor: uint32

    [<DllImport("libc", SetLastError = true)>]
    extern int statx(int directory, string path, int flags, uint32 mask, LinuxStatus& status)

    [<DllImport("libc", SetLastError = true)>]
    extern int private access(string path, int mode)

    [<Struct; StructLayout(LayoutKind.Sequential, Size = 256)>]
    type private DarwinStatus =
        val mutable device: uint32
        val mutable mode: uint16
        val mutable links: uint16
        val mutable inode: uint64
        val mutable owner: uint32

    [<DllImport("libc")>]
    extern uint32 private geteuid()

    [<DllImport("libc", SetLastError = true)>]
    extern int private fstat(int descriptor, DarwinStatus& status)

    [<DllImport("libc", EntryPoint = "fstat$INODE64", SetLastError = true)>]
    extern int private fstatInode64(int descriptor, DarwinStatus& status)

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
        }

    // An empty name inspects the open descriptor. Named entries never follow a leaf symlink.
    let statusAt parent name =
        let code, status =
            if OperatingSystem.IsLinux() then
                let mutable status = Unchecked.defaultof<LinuxStatus>
                let flags = if name = "" then 0x1000 else 0x100
                let code = statx (parent, name, flags, 0x10bu, &status)

                if code = 0 && status.mask &&& 0x10bu <> 0x10bu then
                    raise (IOException "Cannot verify file identity and permissions.")

                code,
                {
                    mode = status.mode
                    owner = status.owner
                    inode = status.inode
                    device = (uint64 status.deviceMajor <<< 32) ||| uint64 status.deviceMinor
                }
            else
                let mutable status = Unchecked.defaultof<DarwinStatus>
                let arm = RuntimeInformation.ProcessArchitecture = Architecture.Arm64

                let code =
                    if name = "" then
                        if arm then
                            fstat (parent, &status)
                        else
                            fstatInode64 (parent, &status)
                    elif arm then
                        fstatat (parent, name, &status, 0x20)
                    else
                        fstatat64 (parent, name, &status, 0x20)

                code,
                {
                    mode = status.mode
                    owner = status.owner
                    inode = status.inode
                    device = uint64 status.device
                }

        if code = 0 then
            Some status
        elif Marshal.GetLastPInvokeError() = 2 && name <> "" then
            None
        else
            raise (IOException("Cannot inspect file.", ComponentModel.Win32Exception(Marshal.GetLastPInvokeError())))

    let isOwnedRegularFile (input: FileStream) =
        let status =
            statusAt (Galatea.UnixFileStatus.descriptor input.SafeFileHandle) ""
            |> Option.get

        status.mode &&& 0xf000us = 0x8000us && status.owner = geteuid ()

    let linuxExecutable path =
        let mutable status = Unchecked.defaultof<LinuxStatus>

        statx (-100, path, 0, 0x3u, &status) = 0
        && status.mask &&& 0x3u = 0x3u
        && status.mode &&& 0xF000us = 0x8000us
        && status.mode &&& 0o111us <> 0us
        && access (path, 1) = 0

    [<DllImport("libc")>]
    extern nativeint private realpath(string path, nativeint buffer)

    [<DllImport("libc")>]
    extern void private free(nativeint buffer)

    let trustedLinuxExecutable path =
        let buffer = realpath (path, 0n)

        if buffer = 0n then
            None
        else
            try
                let resolved = Marshal.PtrToStringUTF8 buffer |> nonNull

                let user = geteuid ()

                let rec protectedPath path =
                    let mutable status = Unchecked.defaultof<LinuxStatus>

                    statx (-100, path, 0x100, 0xbu, &status) = 0
                    && status.mask &&& 0xbu = 0xbu
                    && (status.owner = 0u || status.owner = user)
                    && status.mode &&& 0o022us = 0us
                    && (match Path.GetDirectoryName path with
                        | null -> true
                        | parent -> protectedPath parent)

                if linuxExecutable resolved && protectedPath resolved then
                    Some resolved
                else
                    None
            finally
                free buffer

    let fullPathFrom = Galatea.HostPaths.fullPathFrom
    let fullPath = Galatea.HostPaths.fullPath

    let internal samePath left right = Galatea.HostPaths.samePath left right

    let internal within parent candidate =
        Galatea.HostPaths.within parent candidate

    let internal isLink (path: string) =
        try
            File.GetAttributes(path).HasFlag FileAttributes.ReparsePoint
        with
        | :? FileNotFoundException
        | :? DirectoryNotFoundException -> false

    /// Whether `path` or any of its ancestors is a link or other reparse point.
    let rec internal containsLink (path: string) =
        isLink path
        || (match Path.GetDirectoryName path with
            | null
            | "" -> false
            | parent -> containsLink parent)

    let resolveRealPath = Galatea.HostPaths.resolveRealPath
