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

    [<DllImport("libc", ExactSpelling = true, SetLastError = true)>]
    extern int private renameat(
        int parent,
        [<MarshalAs(UnmanagedType.LPUTF8Str)>] string name,
        int targetParent,
        [<MarshalAs(UnmanagedType.LPUTF8Str)>] string target
    )

    [<DllImport("libc", ExactSpelling = true, SetLastError = true)>]
    extern int private unlinkat(int parent, [<MarshalAs(UnmanagedType.LPUTF8Str)>] string name, int flags)

    [<DllImport("libc", ExactSpelling = true, SetLastError = true)>]
    extern int private mkdirat(int parent, [<MarshalAs(UnmanagedType.LPUTF8Str)>] string name, uint32 mode)

    [<DllImport("libc", ExactSpelling = true, SetLastError = true)>]
    extern int private linkat(
        int parent,
        [<MarshalAs(UnmanagedType.LPUTF8Str)>] string name,
        int targetParent,
        [<MarshalAs(UnmanagedType.LPUTF8Str)>] string target,
        int flags
    )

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

            if Galatea.UnixFileStatus.setNonBlocking fd false <> 0 then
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

    let withParent directoryPath (parts: string array) action =
        let flags = Galatea.UnixFileStatus.openFlags ()
        // Ancestors only need search permission. Linux O_PATH and Darwin O_SEARCH supply a dirfd for openat.
        let parentFlags = flags.search ||| flags.openDirectory

        let mutable parent =
            NativeFile.openFile (directoryPath, parentFlags) |> checkDescriptor

        try
            for index in 0 .. parts.Length - 2 do
                let segment = parts[index]

                let next =
                    Galatea.UnixFileStatus.openat (parent, segment, parentFlags ||| flags.noFollow)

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

    let withFileParent (path: string) action =
        if
            not (Path.IsPathFullyQualified path)
            || Path.GetFullPath path <> path
            || Path.EndsInDirectorySeparator path
            || path.Contains '\u0000'
        then
            invalidArg (nameof path) "Expected a normalized absolute file path."

        withParent "/" (path.Substring(1).Split('/')) action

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

    let private replace parent name (bytes: byte[]) mode commit =
        let temporary = Guid.NewGuid().ToString("N") + ".galatea.tmp"
        let flags = Galatea.UnixFileStatus.openFlags ()

        let fd =
            Galatea.UnixFileStatus.openAtCreate
                parent
                temporary
                (flags.writeOnly
                 ||| flags.closeOnExec
                 ||| flags.create
                 ||| flags.exclusive
                 ||| flags.noFollow)
                0o600

        if fd < 0 then
            fail "create temporary file" (Marshal.GetLastPInvokeError())

        use handle = new SafeFileHandle(nativeint fd, true)
        use output = new FileStream(handle, FileAccess.Write)

        let created =
            Galatea.UnixFileStatus.statusHandle handle
            |> Option.defaultWith (fun () -> raise (IOException "Cannot inspect the prepared temporary file."))

        let stillOwned () =
            Galatea.UnixFileStatus.statusAt parent temporary
            |> Option.exists (fun entry -> entry.device = created.device && entry.inode = created.inode)

        let mutable published = false

        let publish () =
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
            output.Write bytes
            output.Flush true
            File.SetUnixFileMode(output.SafeFileHandle, mode)
            let result = commit publish
            result, published
        finally
            if
                not published
                && stillOwned ()
                && unlinkat (parent, temporary, 0) <> 0
                && Marshal.GetLastPInvokeError() <> 2
            then
                fail "remove temporary file" (Marshal.GetLastPInvokeError())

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

    let private openDirectoryNoFollow parent name =
        let flags = Galatea.UnixFileStatus.openFlags ()
        Galatea.UnixFileStatus.openat (parent, name, flags.openDirectory ||| flags.noFollow)

    let private directoryRemovalFlag = if OperatingSystem.IsMacOS() then 0x80 else 0x200

    let private sameEntry (expected: Galatea.UnixFileStatus.FileStatus) (actual: Galatea.UnixFileStatus.FileStatus) =
        actual.device = expected.device && actual.inode = expected.inode

    let private stillOwned parent name expected =
        Galatea.UnixFileStatus.statusAt parent name
        |> Option.exists (sameEntry expected)

    let private unlinkOwned parent name expected flags =
        if stillOwned parent name expected then
            if unlinkat (parent, name, flags) = 0 then
                true
            else
                let error = Marshal.GetLastPInvokeError()
                let notEmpty = if OperatingSystem.IsMacOS() then 66 else 39

                if error <> 2 && (flags = 0 || (error <> notEmpty && error <> 17)) then
                    fail "remove copied file or directory" error

                false
        else
            false

    let private removeOwned parent name expected flags =
        if unlinkOwned parent name expected flags then
            sync parent

    let private copyFileBelowNoOverwrite root register sourceDirectory targetDirectory name =
        let flags = Galatea.UnixFileStatus.openFlags ()

        use source =
            new SafeFileHandle(nativeint (openDirectoryNoFollow root sourceDirectory |> checkDescriptor), true)

        use input = Galatea.UnixFileStatus.withDescriptor source (fun fd -> openAt fd name)
        let sourceMode = File.GetUnixFileMode input.SafeFileHandle

        let targetFd = openDirectoryNoFollow root targetDirectory

        let targetFd =
            if targetFd < 0 && Marshal.GetLastPInvokeError() = 2 then
                if mkdirat (root, targetDirectory, 0o700u) = 0 then
                    match Galatea.UnixFileStatus.statusAt root targetDirectory with
                    | Some created when created.mode &&& 0xf000us = 0x4000us ->
                        register (fun () -> removeOwned root targetDirectory created directoryRemovalFlag)
                        sync root
                    | _ -> raise (IOException $"Created directory '{targetDirectory}' changed unexpectedly.")
                else
                    let error = Marshal.GetLastPInvokeError()

                    if error <> 17 then
                        fail "create directory" error

                openDirectoryNoFollow root targetDirectory
            else
                targetFd

        use target = new SafeFileHandle(nativeint (checkDescriptor targetFd), true)

        let targetEntry = (Galatea.UnixFileStatus.statusHandle target).Value

        Galatea.UnixFileStatus.withDescriptor target (fun targetFd ->
            let destinationExists () =
                match Galatea.UnixFileStatus.statusAt targetFd name with
                | Some entry when entry.mode &&& 0xf000us = 0x8000us -> true
                | Some _ -> raise (IOException $"Destination '{name}' must be a regular file without links.")
                | None -> false

            if destinationExists () then
                false
            else
                let temporary = "." + Guid.NewGuid().ToString("N") + ".galatea.tmp"

                let fd =
                    Galatea.UnixFileStatus.openAtCreate
                        targetFd
                        temporary
                        (flags.writeOnly
                         ||| flags.closeOnExec
                         ||| flags.create
                         ||| flags.exclusive
                         ||| flags.noFollow)
                        0o600
                    |> checkDescriptor

                use handle = new SafeFileHandle(nativeint fd, true)
                let created = (Galatea.UnixFileStatus.statusHandle handle).Value

                try
                    use output = new FileStream(handle, FileAccess.Write)
                    input.CopyTo output
                    File.SetUnixFileMode(output.SafeFileHandle, sourceMode)
                    output.Flush true

                    if not (stillOwned targetFd temporary created) then
                        raise (IOException "Prepared temporary file changed before publication.")

                    if linkat (targetFd, temporary, targetFd, name, 0) = 0 then
                        register (fun () ->
                            if stillOwned root targetDirectory targetEntry then
                                use parent =
                                    new SafeFileHandle(
                                        nativeint (openDirectoryNoFollow root targetDirectory |> checkDescriptor),
                                        true
                                    )

                                if
                                    Galatea.UnixFileStatus.statusHandle parent
                                    |> Option.exists (sameEntry targetEntry)
                                then
                                    Galatea.UnixFileStatus.withDescriptor parent (fun fd ->
                                        removeOwned fd name created 0))

                        true
                    else
                        let error = Marshal.GetLastPInvokeError()

                        if error = 17 && destinationExists () then
                            false
                        else
                            fail "publish file" error
                finally
                    unlinkOwned targetFd temporary created 0 |> ignore
                    sync targetFd)

    /// Keeps successful copies only if the operation that uses them succeeds.
    let withCopyRollback root action =
        withFileParent root (fun parent name ->
            use directory =
                new SafeFileHandle(nativeint (openDirectoryNoFollow parent name |> checkDescriptor), true)

            Galatea.UnixFileStatus.withDescriptor directory (fun fd ->
                let mutable undo = []
                let register remove = undo <- remove :: undo
                let mutable keep = false

                try
                    let result = action (copyFileBelowNoOverwrite fd register)
                    keep <- Result.isOk result
                    result
                finally
                    if not keep then
                        let mutable failure = None

                        for remove in undo do
                            try
                                remove ()
                            with
                            | :? IOException
                            | :? UnauthorizedAccessException as error ->
                                if failure.IsNone then
                                    failure <-
                                        Some(System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture error)

                        failure |> Option.iter (fun error -> error.Throw())))
