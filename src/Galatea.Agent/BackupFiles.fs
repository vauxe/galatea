namespace Galatea.Agent

open System
open System.ComponentModel
open System.IO
open System.Runtime.InteropServices
open Microsoft.Win32.SafeHandles
open Galatea.UnixFileStatus

/// Source names are opened relative to the directory being enumerated, even if it gets renamed.
module internal BackupFiles =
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

    let private failure relative (code: int) =
        IOException($"Cannot copy '%s{relative}' as a regular file or directory: %s{(Win32Exception code).Message}")

    let private tryOpen parent name relative optional =
        match tryOpenAt parent name relative with
        | None when not optional -> raise (failure relative 2)
        | handle -> handle

    let private unsupported relative =
        IOException $"Cannot copy '%s{relative}': expected a regular file or directory."

    let private eachName parent relative action =
        use handle = (tryOpen parent "." relative false).Value

        let openDirectory =
            if
                OperatingSystem.IsMacOS()
                && RuntimeInformation.ProcessArchitecture = Architecture.X64
            then
                darwinFdOpenDir64
            else
                fdopendir

        let dir = openDirectory (descriptor handle)

        if dir = 0n then
            raise (failure relative (Marshal.GetLastPInvokeError()))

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

            while reading do
                let row = next dir

                if row = 0n then
                    let code = Marshal.GetLastPInvokeError()

                    if code <> 0 then
                        raise (failure relative code)

                    reading <- false
                else
                    let name = Marshal.PtrToStringUTF8(row + nativeint offset) |> nonNull

                    if name <> "." && name <> ".." then
                        action name
        finally
            closedir dir |> ignore

    let private writeFile (handle: SafeFileHandle) target preserveAttributes =
        use input = new FileStream(handle, FileAccess.Read)

        use output =
            new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None)

        input.CopyTo output

        if preserveAttributes then
            output.Flush()
            File.SetUnixFileMode(output.SafeFileHandle, File.GetUnixFileMode input.SafeFileHandle)
            File.SetLastWriteTimeUtc(output.SafeFileHandle, File.GetLastWriteTimeUtc input.SafeFileHandle)

    let private copy fd snapshot =
        let rec copyDirectory parent relative destination =
            createPrivateDirectory destination

            eachName parent relative (fun name ->
                let child = Path.Combine(relative, name)
                use handle = (tryOpen parent name child false).Value
                let next = descriptor handle
                let path = Path.Combine(destination, name)

                match Galatea.UnixFileStatus.descriptorType next with
                | 0x8000 -> writeFile handle path true
                | 0x4000 -> copyDirectory next child path
                | _ -> raise (unsupported child))

        for name in [ "galatea.sqlite"; "galatea.sqlite-wal"; "galatea.sqlite-journal" ] do
            match tryOpen fd name name (name <> "galatea.sqlite") with
            | Some handle ->
                use file = handle

                if Galatea.UnixFileStatus.descriptorType (descriptor file) <> 0x8000 then
                    raise (unsupported name)

                writeFile file (Path.Combine(snapshot, name)) false
            | None -> ()

        match tryOpen fd "sessions" "sessions" true with
        | Some handle ->
            use directory = handle
            let sessions = descriptor directory

            if Galatea.UnixFileStatus.descriptorType sessions <> 0x4000 then
                raise (unsupported "sessions")

            copyDirectory sessions "sessions" (Path.Combine(snapshot, "sessions"))
        | None -> ()

    let withLockedSource source action =
        // An absolute pathname ignores openat's directory argument on both platforms.
        let source = Path.TrimEndingDirectorySeparator(Path.GetFullPath source)
        use root = (tryOpen -1 source "." false).Value
        let fd = descriptor root

        if Galatea.UnixFileStatus.descriptorType fd <> 0x4000 then
            raise (unsupported ".")

        use sourceLock =
            tryStoreLock fd "store.lock" StoreLockMode.Exclusive |> Option.toObj

        let copyTo snapshot =
            copy fd snapshot

            // A lockless archive can be read on read-only media. A Host must create its lock before writing.
            if isNull sourceLock then
                use appeared = tryOpenAt fd "store.lock" "store.lock" |> Option.toObj

                if not (isNull appeared) then
                    raise (IOException "The source store opened while it was being copied.")

        action copyTo
