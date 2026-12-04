namespace Galatea.App.Common

open System
open System.IO
open System.Runtime.InteropServices

/// Path and file identity checks shared by host boundaries.
module internal HostFilePath =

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

    let isOwnedRegularFile (input: FileStream) =
        let descriptor = int (input.SafeFileHandle.DangerousGetHandle())

        let code, mode, owner =
            if OperatingSystem.IsLinux() then
                let mutable status = Unchecked.defaultof<LinuxStatus>
                let code = statx (descriptor, "", 0x1000, 0x9u, &status)

                if code = 0 && status.mask &&& 0x9u <> 0x9u then
                    raise (IOException "Cannot verify file type and ownership.")

                code, status.mode, status.owner
            else
                let mutable status = Unchecked.defaultof<DarwinStatus>

                let code =
                    if RuntimeInformation.ProcessArchitecture = Architecture.Arm64 then
                        fstat (descriptor, &status)
                    else
                        fstatInode64 (descriptor, &status)

                code, status.mode, status.owner

        if code <> 0 then
            raise (
                IOException("Cannot inspect open file.", ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()))
            )

        mode &&& 0xF000us = 0x8000us && owner = geteuid ()

    let linuxExecutable path =
        let mutable status = Unchecked.defaultof<LinuxStatus>

        statx (-100, path, 0, 0x3u, &status) = 0
        && status.mask &&& 0x3u = 0x3u
        && status.mode &&& 0xF000us = 0x8000us
        && status.mode &&& 0o111us <> 0us
        && access (path, 1) = 0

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
