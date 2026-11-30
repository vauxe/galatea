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

    /// The absolute form of `path`, or the reason it has none.
    let fullPathFrom (baseDirectory: string) (path: string) =
        try
            Ok(Path.GetFullPath(path, baseDirectory))
        with
        | :? ArgumentException as failure -> Error failure.Message
        | :? NotSupportedException as failure -> Error failure.Message
        | :? PathTooLongException as failure -> Error failure.Message

    let fullPath (path: string) =
        fullPathFrom (Directory.GetCurrentDirectory()) path

    let internal samePath left right =
        String.Equals(left, right, StringComparison.Ordinal)

    /// Whether the full path `candidate` is `parent` or lies beneath it.
    let internal within parent candidate =
        if samePath parent candidate then
            true
        else
            let prefix =
                if Path.EndsInDirectorySeparator parent then
                    parent
                else
                    parent + Path.DirectorySeparatorChar.ToString()

            candidate.StartsWith(prefix, StringComparison.Ordinal)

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

    /// Resolves links in every existing component and keeps the unresolved suffix of a new path.
    let resolveRealPath path =
        let rec resolve remaining (path: string) =
            match Path.GetDirectoryName path with
            | null -> Ok(path, remaining)
            | parent ->
                resolve remaining parent
                |> Result.bind (fun (parent, remaining) ->
                    let candidate = Path.Combine(parent, Path.GetFileName path |> nonNull)

                    match FileInfo(candidate).LinkTarget with
                    | null -> Ok(candidate, remaining)
                    | target when remaining > 0 -> fullPathFrom parent target |> Result.bind (resolve (remaining - 1))
                    | _ -> Error $"Too many symbolic links while resolving %s{path}.")

        try
            fullPath path
            |> Result.bind (Path.TrimEndingDirectorySeparator >> resolve 40)
            |> Result.map fst
        with
        | :? IOException
        | :? UnauthorizedAccessException as failure -> Error failure.Message

    let childDirectory dataDirectory parent supplied =
        let openDirectory (path: string) =
            if Directory.Exists path then
                Ok path
            else
                Error "agent workdir must be an existing directory."

        let directory =
            fullPath parent
            |> Result.bind (fun parentPath ->
                resolveRealPath parentPath
                |> Result.bind (fun realParent ->
                    fullPathFrom parentPath supplied
                    |> Result.map (fun path ->
                        let path = Path.TrimEndingDirectorySeparator path

                        let candidate =
                            if within parentPath path then
                                Path.GetFullPath(Path.GetRelativePath(parentPath, path), realParent)
                                |> Path.TrimEndingDirectorySeparator
                            else
                                path

                        realParent, candidate)))

        directory
        |> Result.bind (fun (parent, path) ->
            if samePath parent path || not (within parent path) then
                Error "agent workdir must be strictly inside the parent Session's directory."
            else
                openDirectory path
                |> Result.bind resolveRealPath
                |> Result.bind (fun realPath ->
                    if not (samePath path realPath) then
                        Error "agent workdir must not traverse symbolic links."
                    else
                        let components =
                            Path.GetRelativePath(parent, path).Split Path.DirectorySeparatorChar

                        resolveRealPath dataDirectory
                        |> Result.bind (fun data ->
                            if
                                within data path
                                || Array.exists
                                    (fun part -> String.Equals(part, ".git", StringComparison.OrdinalIgnoreCase))
                                    components
                            then
                                Error "agent workdir must be outside Galatea data and Git metadata."
                            else
                                Ok path)))
