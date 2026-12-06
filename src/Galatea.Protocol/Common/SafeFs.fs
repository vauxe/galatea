namespace Galatea.App.Common

open System
open System.IO
open System.Runtime.InteropServices
open Microsoft.Win32.SafeHandles

module internal SafeFs =
    module private NativeFile =
        [<DllImport("libc", EntryPoint = "open", ExactSpelling = true, SetLastError = true)>]
        extern int openFile([<MarshalAs(UnmanagedType.LPUTF8Str)>] string path, int flags)


        [<DllImport("libc", ExactSpelling = true, SetLastError = true)>]
        extern nativeint readlinkat(
            int dirfd,
            [<MarshalAs(UnmanagedType.LPUTF8Str)>] string pathname,
            byte& buffer,
            unativeint size
        )

        [<DllImport("libc")>]
        extern int close(int fd)

    // The runtime shim passes the variadic mode argument correctly on Darwin arm64.
    [<DllImport("System.Native", SetLastError = true)>]
    extern nativeint private SystemNative_OpenAt(nativeint parent, string path, int flags, int mode)

    [<DllImport("libc", ExactSpelling = true, SetLastError = true)>]
    extern int private mkdirat(int parent, [<MarshalAs(UnmanagedType.LPUTF8Str)>] string name, uint32 mode)


    [<DllImport("libc", ExactSpelling = true, SetLastError = true)>]
    extern int private renameat(
        int parent,
        [<MarshalAs(UnmanagedType.LPUTF8Str)>] string name,
        int targetParent,
        [<MarshalAs(UnmanagedType.LPUTF8Str)>] string target
    )

    [<DllImport("libc", ExactSpelling = true, SetLastError = true)>]
    extern int private unlinkat(int parent, [<MarshalAs(UnmanagedType.LPUTF8Str)>] string name, int flags)

    // Uses F_GETFL/F_SETFL and preserves the other descriptor status flags.
    [<DllImport("System.Native", SetLastError = true)>]
    extern int private SystemNative_FcntlSetIsNonBlocking(nativeint fd, int value)

    let private fail = Galatea.UnixFileStatus.failIo

    let private loopError () =
        if OperatingSystem.IsMacOS() then 62 else 40

    let private checkDescriptor fd =
        if fd < 0 then
            fail "open file" (Marshal.GetLastPInvokeError())

        fd

    let private regularStream fd =
        let handle = new SafeFileHandle(nativeint fd, true)

        try
            if Galatea.UnixFileStatus.handleType handle <> 0x8000 then
                raise (NotSupportedException "bounded file input must be seekable")

            if SystemNative_FcntlSetIsNonBlocking(nativeint fd, 0) <> 0 then
                fail "set blocking file input" (Marshal.GetLastPInvokeError())

            new FileStream(handle, FileAccess.Read)
        with _ ->
            handle.Dispose()
            reraise ()

    let openFile refuseFinalLink path =
        let flags = (Galatea.UnixFileStatus.openFlags ()).readOnly refuseFinalLink
        NativeFile.openFile (path, flags) |> checkDescriptor |> regularStream

    let openAt parent name =
        Galatea.UnixFileStatus.openat (parent, name, (Galatea.UnixFileStatus.openFlags ()).readOnly true)
        |> checkDescriptor
        |> regularStream

    let withParent directoryPath (parts: string array) create action =
        let flags = Galatea.UnixFileStatus.openFlags ()
        // Ancestors only need search permission. Linux O_PATH and Darwin O_SEARCH supply a dirfd for openat.
        let parentFlags = flags.search ||| flags.openDirectory

        let mutable parent =
            NativeFile.openFile (directoryPath, parentFlags) |> checkDescriptor

        try
            for index in 0 .. parts.Length - 2 do
                let segment = parts[index]

                let openSegment () =
                    Galatea.UnixFileStatus.openat (parent, segment, parentFlags ||| flags.noFollow)

                let mutable next = openSegment ()

                if next < 0 && Marshal.GetLastPInvokeError() = 2 && create then
                    if mkdirat (parent, segment, 0o777u) <> 0 && Marshal.GetLastPInvokeError() <> 17 then
                        fail "create directory" (Marshal.GetLastPInvokeError())

                    next <- openSegment ()

                if next < 0 then
                    let code = Marshal.GetLastPInvokeError()
                    // Linux returns ENOTDIR for O_DIRECTORY | O_NOFOLLOW on an intermediate symlink.
                    let mutable firstByte = 0uy

                    if code = 20 && NativeFile.readlinkat (parent, segment, &firstByte, 1un) >= 0n then
                        fail "open symbolic link" (loopError ())

                    fail "open directory" code

                NativeFile.close parent |> ignore
                parent <- next

            action parent (Array.last parts)
        finally
            NativeFile.close parent |> ignore

    let withFileParent (path: string) create action =
        if
            not (Path.IsPathFullyQualified path)
            || Path.GetFullPath path <> path
            || Path.EndsInDirectorySeparator path
            || path.Contains '\u0000'
        then
            invalidArg (nameof path) "Expected a normalized absolute file path."

        withParent "/" (path.Substring(1).Split('/')) create action

    let private sync = Galatea.UnixFileStatus.sync

    let private withSyncDirectory directory action =
        Galatea.UnixFileStatus.withSyncDirectory directory action

    let syncDirectory = Galatea.UnixFileStatus.syncDirectory

    let private parentDirectory (path: string) =
        match Path.GetDirectoryName path with
        | NonNull parent when parent.Length > 0 -> parent
        | _ -> raise (IOException $"Path has no parent directory: '{path}'.")

    let rec ensurePrivateDirectory syncParent (directory: string) =
        if not (Directory.Exists directory) then
            let parent = parentDirectory directory
            ensurePrivateDirectory syncParent parent
            let created = Galatea.UnixFileStatus.mkdir (directory, 0o700u) = 0

            if not created then
                let code = Marshal.GetLastPInvokeError()

                if code <> 17 || not (Directory.Exists directory) then
                    fail "create directory" code

            try
                syncParent parent
            with _ ->
                if created then
                    Directory.Delete directory

                reraise ()

    let private withTemporary parent createMode action =
        let temporary = Guid.NewGuid().ToString("N") + ".galatea.tmp"
        // PAL_O_WRONLY | PAL_O_CLOEXEC | PAL_O_CREAT | PAL_O_EXCL
        let fd = SystemNative_OpenAt(nativeint parent, temporary, 0x71, createMode)

        if fd < 0n then
            fail "create temporary file" (Marshal.GetLastPInvokeError())

        use handle = new SafeFileHandle(fd, true)
        use output = new FileStream(handle, FileAccess.Write)

        let created =
            Galatea.UnixFileStatus.statusHandle handle
            |> Option.defaultWith (fun () -> raise (IOException "Cannot inspect the prepared temporary file."))

        let stillOwned () =
            Galatea.UnixFileStatus.statusAt parent temporary
            |> Option.exists (fun entry -> entry.device = created.device && entry.inode = created.inode)

        let mutable published = false

        let publish name =
            if not (stillOwned ()) then
                raise (IOException "Prepared temporary file changed before publication.")

            match Galatea.UnixFileStatus.statusAt parent name with
            | Some entry when entry.mode &&& 0xf000us = 0xa000us ->
                raise (IOException("Write path contains a symbolic link: " + name))
            | _ -> ()

            if renameat (parent, temporary, parent, name) <> 0 then
                fail "replace file" (Marshal.GetLastPInvokeError())

            published <- true

        try
            let result = action output created publish
            result, published
        finally
            if
                not published
                && stillOwned ()
                && unlinkat (parent, temporary, 0) <> 0
                && Marshal.GetLastPInvokeError() <> 2
            then
                fail "remove temporary file" (Marshal.GetLastPInvokeError())

    let private replace parent name (bytes: byte[]) mode commit =
        withTemporary parent 0o600 (fun output _ publish ->
            output.Write bytes
            output.Flush true
            File.SetUnixFileMode(output.SafeFileHandle, mode)
            commit (fun () -> publish name))

    let syncWorkspaceParent parent =
        let fd =
            Galatea.UnixFileStatus.openat (parent, ".", (Galatea.UnixFileStatus.openFlags ()).openDirectory)

        // Search and write permission suffice for publication in a workspace.
        if fd >= 0 then
            try
                sync fd
            finally
                NativeFile.close fd |> ignore
        elif Marshal.GetLastPInvokeError() <> 13 then
            fail "open directory for sync" (Marshal.GetLastPInvokeError())

    /// The caller syncs the pinned parent after leaving its commit gate.
    let replaceAt parent name bytes mode commit =
        // An empty mode probe lets the kernel apply the current umask and directory defaults.
        // Never change the host's process-wide umask or write content into the probe.
        let finalMode =
            mode
            |> Option.defaultWith (fun () ->
                withTemporary parent 0o666 (fun _ created _ -> enum<UnixFileMode>(int created.mode &&& 0o666))
                |> fst)

        replace parent name bytes finalMode commit |> fst

    let replaceFile (path: string) bytes mode commit =
        withSyncDirectory (parentDirectory path) (fun parent ->
            let result, published = replace parent (Path.GetFileName path) bytes mode commit

            if published then
                sync parent

            result)

    let writePrivate path bytes =
        replaceFile path bytes (enum 0o600) (fun publish -> publish ())

    let delete (path: string) =
        withSyncDirectory (parentDirectory path) (fun parent ->
            if unlinkat (parent, Path.GetFileName path, 0) = 0 then
                sync parent
            elif Marshal.GetLastPInvokeError() <> 2 then
                fail "remove file" (Marshal.GetLastPInvokeError()))
