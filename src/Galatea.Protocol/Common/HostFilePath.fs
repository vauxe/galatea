namespace Galatea.App.Common

open System
open System.IO
open System.Runtime.InteropServices

/// Path and file identity checks shared by host boundaries.
module internal HostFilePath =

    [<DllImport("libc", ExactSpelling = true, SetLastError = true)>]
    extern int private access([<MarshalAs(UnmanagedType.LPUTF8Str)>] string path, int mode)

    [<DllImport("libc")>]
    extern uint32 geteuid()

    let isOwnedRegularFile (input: FileStream) =
        Galatea.UnixFileStatus.statusHandle input.SafeFileHandle
        |> Option.exists (fun status -> status.mode &&& 0xf000us = 0x8000us && status.owner = geteuid ())

    let linuxExecutable path =
        Galatea.UnixFileStatus.tryExecutableMode path
        |> Option.exists (fun mode -> mode &&& 0xF000us = 0x8000us && mode &&& 0o111us <> 0us && access (path, 1) = 0)

    [<DllImport("libc", ExactSpelling = true)>]
    extern nativeint private realpath([<MarshalAs(UnmanagedType.LPUTF8Str)>] string path, nativeint buffer)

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
                    Galatea.UnixFileStatus.tryPathPermissions path
                    |> Option.exists (fun status ->
                        (status.owner = 0u || status.owner = user) && status.mode &&& 0o022us = 0us)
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
            File.GetAttributes(path) &&& FileAttributes.ReparsePoint
            <> enum<FileAttributes> 0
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
    let internal hasDatabase = Galatea.HostPaths.hasDatabase
