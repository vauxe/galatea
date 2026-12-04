namespace Galatea.App.Common

open System
open System.ComponentModel
open System.IO
open System.Runtime.InteropServices
open System.Text
open System.Threading
open System.Threading.Tasks
open Microsoft.Win32.SafeHandles

// Complete-value reads fail as a whole on overflow or malformed UTF-8.
module internal BoundedIO =

    let isMissing (failure: exn) =
        match failure with
        | :? FileNotFoundException
        | :? DirectoryNotFoundException -> true
        | :? IOException ->
            match failure.InnerException with
            | :? Win32Exception as error -> error.NativeErrorCode = 2
            | _ -> false
        | _ -> false

    let private loopError () =
        if OperatingSystem.IsMacOS() then 62 else 40

    let isSymlinkLoop (failure: exn) =
        match failure.InnerException with
        | :? Win32Exception as error -> error.NativeErrorCode = loopError ()
        | _ -> false

    let tryFile action =
        try
            Ok(action ())
        with
        | :? IOException
        | :? InvalidDataException
        | :? NotSupportedException
        | :? UnauthorizedAccessException
        | :? DecoderFallbackException as failure -> Error failure

    let private readChunks maximum (buffer: 'T[]) (read: Memory<'T> -> ValueTask<int>) append =
        task {
            let mutable total = 0L
            let mutable reading = true
            let mutable exceeded = false

            while reading && not exceeded do
                let! count = read (buffer.AsMemory())

                if count = 0 then
                    reading <- false
                elif int64 count > maximum - total then
                    exceeded <- true
                else
                    append buffer count
                    total <- total + int64 count

            return exceeded
        }

    let readStreamUsing maximum overflow read finish =
        task {
            use output = new MemoryStream()

            let! exceeded =
                readChunks maximum (Array.zeroCreate<byte> 8192) read (fun buffer count ->
                    output.Write(buffer, 0, count))

            if exceeded then
                raise (overflow ())

            return finish output
        }

    let readStreamWith maximum overflow cancellation (stream: Stream) finish =
        readStreamUsing maximum overflow (fun (buffer: Memory<byte>) -> stream.ReadAsync(buffer, cancellation)) finish

    let readStream maximum overflow cancellation stream =
        readStreamWith maximum overflow cancellation stream _.ToArray()

    // TextReader limits count UTF-16 characters, preserving the activation-output contract.
    let readText maximum (cancellation: CancellationToken) (reader: TextReader) =
        task {
            let output = StringBuilder()

            let! exceeded =
                readChunks
                    (int64 maximum)
                    (Array.zeroCreate<char> 4096)
                    (fun buffer -> reader.ReadAsync(buffer, cancellation))
                    (fun buffer count -> output.Append(buffer, 0, count) |> ignore)

            return if exceeded then Error() else Ok(output.ToString())
        }

    module private NativeFile =
        [<DllImport("libc", EntryPoint = "open", SetLastError = true)>]
        extern int openFile(string path, int flags)

        [<DllImport("libc", SetLastError = true)>]
        extern int openat(int dirfd, string pathname, int flags)

        [<DllImport("libc", SetLastError = true)>]
        extern nativeint readlinkat(int dirfd, string pathname, byte[] buffer, unativeint size)

        [<DllImport("libc")>]
        extern int close(int fd)

    let private validateLimit maxBytes =
        if maxBytes <= 0 then
            invalidArg (nameof maxBytes) "the byte limit must be positive"

    let private tooLarge label maxBytes =
        InvalidDataException(sprintf "%s exceeds the configured limit of %d bytes" label maxBytes)

    let private unixFlags () =
        if OperatingSystem.IsMacOS() then
            0x4, 0x100, 0x100000, 0x1000000
        elif OperatingSystem.IsLinux() then
            match RuntimeInformation.ProcessArchitecture with
            | Architecture.Arm64
            | Architecture.Arm -> 0x800, 0x8000, 0x4000, 0x80000
            | Architecture.X64
            | Architecture.X86 -> 0x800, 0x20000, 0x10000, 0x80000
            | _ -> raise (PlatformNotSupportedException "unsupported Linux file-open flags")
        else
            raise (PlatformNotSupportedException "bounded non-blocking file input is unsupported on this OS")

    let private openError (code: int) =
        IOException("could not open bounded file input", Win32Exception code)

    let private checkDescriptor fd =
        if fd < 0 then
            raise (openError (Marshal.GetLastPInvokeError()))

        fd

    let private seekableStream descriptor =
        let handle = new SafeFileHandle(nativeint descriptor, true)

        try
            let stream = new FileStream(handle, FileAccess.Read)

            if stream.CanSeek then
                stream
            else
                stream.Dispose()
                raise (NotSupportedException "bounded file input must be seekable")
        with _ ->
            handle.Dispose()
            reraise ()

    let private openFile refuseFinalLink path =
        let nonBlock, noFollow, _, closeOnExec = unixFlags ()
        let flags = nonBlock ||| closeOnExec ||| (if refuseFinalLink then noFollow else 0)
        NativeFile.openFile (path, flags) |> checkDescriptor |> seekableStream

    let private openDirectBelow directoryPath (parts: string array) =
        let nonBlock, noFollow, directory, closeOnExec = unixFlags ()
        // Ancestors only need search permission. Linux O_PATH and Darwin O_SEARCH supply a dirfd for openat.
        let search = if OperatingSystem.IsMacOS() then 0x40000000 else 0x200000
        let parentFlags = search ||| directory ||| closeOnExec

        let mutable parent =
            NativeFile.openFile (directoryPath, parentFlags) |> checkDescriptor

        try
            for index in 0 .. parts.Length - 2 do
                let segment = parts[index]

                let next = NativeFile.openat (parent, segment, parentFlags ||| noFollow)

                if next < 0 then
                    let code = Marshal.GetLastPInvokeError()
                    // Linux returns ENOTDIR for O_DIRECTORY | O_NOFOLLOW on an intermediate symlink.
                    if
                        code = 20
                        && NativeFile.readlinkat (parent, segment, Array.zeroCreate 1, 1un) >= 0n
                    then
                        raise (openError (loopError ()))

                    raise (openError code)

                NativeFile.close parent |> ignore
                parent <- next

            NativeFile.openat (parent, Array.last parts, nonBlock ||| noFollow ||| closeOnExec)
            |> checkDescriptor
            |> seekableStream
        finally
            NativeFile.close parent |> ignore

    let openDirectNoFollowPath (path: string) =
        if
            not (Path.IsPathFullyQualified path)
            || path.Contains '\u0000'
            || Path.EndsInDirectorySeparator path
            || Path.GetFullPath path <> path
        then
            invalidArg (nameof path) "Expected a normalized absolute file path."

        openDirectBelow "/" (path.Substring(1).Split('/'))

    // Ancestors may be symlinks. Pin the direct parent directory without following it
    // and open the leaf relative to that descriptor, including during concurrent renames.
    let openDirectChild (file: FileInfo) =
        let directory = file.Directory |> nonNull

        match directory.Parent with
        | Null -> openDirectBelow directory.FullName [| file.Name |]
        | NonNull parent -> openDirectBelow parent.FullName [| directory.Name; file.Name |]

    let openBoundedFile path = openFile false path
    let openDirectFile path = openFile true path

    let readOpenFileWithPrefix (maxBytes: int) label (prefix: byte array) (input: FileStream) =
        validateLimit maxBytes

        if prefix.Length > maxBytes || input.Length > int64 maxBytes then
            raise (tooLarge label maxBytes)

        use value = new MemoryStream(min 8192 maxBytes)
        let buffer = Array.zeroCreate<byte> (min 8192 maxBytes)
        value.Write(prefix)
        let mutable total = prefix.Length
        let mutable reading = true

        while reading do
            let count = input.Read(buffer, 0, buffer.Length)

            if count = 0 then
                reading <- false
            elif count > maxBytes - total then
                raise (tooLarge label maxBytes)
            else
                value.Write(buffer, 0, count)
                total <- total + count

        value.ToArray()

    let readOpenFile maxBytes label input =
        readOpenFileWithPrefix maxBytes label Array.empty input

    let private readFileWith refuseFinalLink maxBytes label path =
        use input = openFile refuseFinalLink path
        readOpenFile maxBytes label input

    let readFile maxBytes label path = readFileWith false maxBytes label path

    let readUtf8File maxBytes label path =
        let bytes = readFile maxBytes label path
        let bom = Encoding.UTF8.Preamble
        let start = if bytes.AsSpan().StartsWith bom then bom.Length else 0
        Utf8.decodeSpan (ReadOnlySpan(bytes, start, bytes.Length - start))

    let readDirectFile maxBytes label path = readFileWith true maxBytes label path

    let tryReadDirectFile maxBytes label path =
        tryFile (fun () -> readDirectFile maxBytes label path)

    let tryReadUtf8File maxBytes label path =
        tryFile (fun () -> readUtf8File maxBytes label path)

/// The caller must stop reading after overflow.
type internal BoundedLineReader(stream: Stream, maximumBytes: int) =
    let buffer = Array.zeroCreate<byte> 4096
    let mutable offset = 0
    let mutable available = 0

    do
        if maximumBytes < 1 then
            invalidArg "maximumBytes" "Expected a positive line limit."

    let decode (bytes: byte array) start count terminated =
        try
            let count =
                if terminated && count > 0 && bytes[start + count - 1] = 13uy then
                    count - 1
                else
                    count

            Some(Ok(Utf8.decodeSpan (ReadOnlySpan(bytes, start, count))))
        with :? DecoderFallbackException ->
            Some(Error "Input line is not valid UTF-8.")

    let overflow = Some(Error "Input line exceeds its byte limit.")

    let refill cancellation =
        task {
            let! count = stream.ReadAsync(buffer.AsMemory(), cancellation)
            offset <- 0
            available <- count
        }

    member _.Read(cancellation: CancellationToken) =
        task {
            if offset = available then
                do! refill cancellation

            if available = 0 then
                return None
            else
                let newline = buffer.AsSpan(offset, available - offset).IndexOf(10uy)

                if newline >= 0 then
                    let start = offset
                    offset <- offset + newline + 1

                    return
                        if newline > maximumBytes then
                            overflow
                        else
                            decode buffer start newline true
                else
                    use line = new MemoryStream()
                    let mutable finished = false
                    let mutable terminated = false
                    let mutable exceeded = false
                    let mutable newline = -1

                    while not finished do
                        let count = if newline < 0 then available - offset else newline
                        let retained = min count (maximumBytes - int line.Length)

                        if retained > 0 then
                            line.Write(buffer, offset, retained)

                        exceeded <- exceeded || retained < count
                        offset <- offset + count

                        if newline >= 0 then
                            offset <- offset + 1
                            terminated <- true
                            finished <- true
                        elif exceeded then
                            finished <- true
                        else
                            do! refill cancellation

                            if available = 0 then
                                finished <- true
                            else
                                newline <- buffer.AsSpan(0, available).IndexOf(10uy)

                    return
                        if exceeded then
                            overflow
                        else
                            decode (line.GetBuffer()) 0 (int line.Length) terminated
        }
