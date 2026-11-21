namespace Galatea.App.Common

open System
open System.ComponentModel
open System.IO
open System.Runtime.InteropServices
open System.Text
open System.Buffers.Binary
open System.Threading
open System.Threading.Tasks
open Microsoft.Win32.SafeHandles

// Complete-value reads fail as a whole on overflow or malformed UTF-8.
module internal BoundedIO =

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

    let readStream maximum overflow (cancellation: CancellationToken) (stream: Stream) =
        task {
            use output = new MemoryStream()

            let! exceeded =
                readChunks
                    maximum
                    (Array.zeroCreate<byte> 8192)
                    (fun buffer -> stream.ReadAsync(buffer, cancellation))
                    (fun buffer count -> output.Write(buffer, 0, count))

            if exceeded then
                raise (overflow ())

            return output.ToArray()
        }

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

    let private validateLimit maxBytes =
        if maxBytes <= 0 then
            invalidArg (nameof maxBytes) "the byte limit must be positive"

    let private tooLarge label maxBytes =
        InvalidDataException(sprintf "%s exceeds the configured limit of %d bytes" label maxBytes)

    // A normal Unix FileStream open can wait indefinitely for a FIFO peer. Open local Unix inputs non-blocking, optionally
    // refuse a final symlink for direct-entry boundaries, then accept only seekable handles. Windows retains its native
    // FileStream path; callers separately validate the directory entry they expose.
    let private openBoundedFile refuseFinalLink (path: string) =
        if OperatingSystem.IsWindows() then
            new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)
        else
            let nonBlocking, noFollow, closeOnExec =
                if OperatingSystem.IsLinux() || OperatingSystem.IsAndroid() then
                    0x800, 0x20000, 0x80000
                elif OperatingSystem.IsMacOS() then
                    0x4, 0x100, 0x1000000
                elif OperatingSystem.IsFreeBSD() then
                    0x4, 0x100, 0x100000
                else
                    raise (PlatformNotSupportedException "bounded non-blocking file input is unsupported on this OS")

            let flags =
                nonBlocking ||| closeOnExec ||| (if refuseFinalLink then noFollow else 0)

            let descriptor = NativeFile.openFile (path, flags)

            if descriptor < 0 then
                let error = Marshal.GetLastPInvokeError()
                raise (IOException("could not open bounded file input", Win32Exception error))

            let handle = new SafeFileHandle(nativeint descriptor, true)

            try
                let stream = new FileStream(handle, FileAccess.Read)

                if stream.CanSeek then
                    stream
                else
                    stream.Dispose()
                    raise (NotSupportedException "bounded file input must be seekable")
            with error ->
                handle.Dispose()
                raise error

    let private readFileWith refuseFinalLink (maxBytes: int) (label: string) (path: string) : byte[] =
        validateLimit maxBytes

        if String.IsNullOrWhiteSpace label then
            invalidArg (nameof label) "a bounded input label must not be blank"

        use input = openBoundedFile refuseFinalLink path

        if input.Length > int64 maxBytes then
            raise (tooLarge label maxBytes)

        use value = new MemoryStream(min 8192 maxBytes)
        let buffer = Array.zeroCreate<byte> (min 8192 maxBytes)
        let mutable total = 0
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

    let readFile maxBytes label path = readFileWith false maxBytes label path

    let readDirectFile maxBytes label path = readFileWith true maxBytes label path

    /// Reads `requestedBytes` from `offset`, or None when the offset is past EOF.
    let readRange (input: FileStream) offset (requestedBytes: int) =
        let fileLength = input.Length

        if offset > fileLength then
            None
        else
            let count = int (min (int64 requestedBytes) (fileLength - offset))
            let bytes = Array.zeroCreate<byte> count
            input.Position <- offset
            input.ReadExactly bytes

            if input.Length <> fileLength then
                raise (IOException "the file length changed while it was read")

            Some(fileLength, bytes)

    let openDirectFile path = openBoundedFile true path

    [<RequireQualifiedAccess>]
    type BeneathFailure =
        | Link
        | Outside
        | Missing
        | NotRegularFile
        | Unavailable of errno: int

    /// Linux lookups bound to a directory descriptor. `openat2` with RESOLVE_BENEATH and
    /// RESOLVE_NO_SYMLINKS refuses every symlink and escape below the root, even when another
    /// process replaces a directory between an earlier path check and this open.
    module Beneath =
        module private Native =
            [<DllImport("libc", EntryPoint = "syscall", SetLastError = true)>]
            extern nativeint openat2(nativeint number, int directory, string path, uint64[] how, unativeint size)

            [<DllImport("libc", SetLastError = true)>]
            extern int statx(int descriptor, string path, int flags, uint32 mask, byte[] buffer)

        /// Linux open(2) flags. Most values are shared across architectures, but arm, arm64, and ppc64le
        /// redefine O_DIRECTORY; their generic value would mean O_DIRECT and make openat2 fail with EINVAL.
        module private OpenFlags =
            let path = 0x200000UL // O_PATH
            let closeOnExec = 0x80000UL // O_CLOEXEC
            let nonBlocking = 0x800UL // O_NONBLOCK

            let directory =
                match RuntimeInformation.ProcessArchitecture with
                | Architecture.Arm
                | Architecture.Arm64
                | Architecture.Ppc64le -> 0x4000UL
                | _ -> 0x10000UL

        let private noMagicLinks = 0x02UL
        let private noSymlinks = 0x04UL
        let private beneath = 0x08UL

        let private openHandle directory path flags resolve =
            // 437 is openat2 on every Linux architecture.
            let fd = Native.openat2 (437n, directory, path, [| flags; 0UL; resolve |], 24un)

            if fd < 0n then
                match Marshal.GetLastPInvokeError() with
                | 40 -> Error BeneathFailure.Link // ELOOP
                | 18 -> Error BeneathFailure.Outside // EXDEV
                | 2
                | 20 -> Error BeneathFailure.Missing // ENOENT, ENOTDIR
                | errno -> Error(BeneathFailure.Unavailable errno)
            else
                Ok(new SafeFileHandle(fd, true))

        let private kind (handle: SafeFileHandle) =
            let status = Array.zeroCreate<byte> 256

            // AT_EMPTY_PATH, STATX_TYPE
            if Native.statx (int (handle.DangerousGetHandle()), "", 0x1000, 1u, status) <> 0 then
                Error(BeneathFailure.Unavailable(Marshal.GetLastPInvokeError()))
            else
                Ok(BinaryPrimitives.ReadUInt16LittleEndian(status.AsSpan(28, 2)) &&& 0xf000us)

        /// Opens the absolute `path` read-only beneath the absolute directory `root`, whose own
        /// components must not be symlinks. A directory is returned only when `directory` is true;
        /// otherwise the result is a regular file.
        let openRead (root: string) (path: string) directory =
            match
                openHandle
                    -100
                    root
                    (OpenFlags.path ||| OpenFlags.directory ||| OpenFlags.closeOnExec)
                    (noMagicLinks ||| noSymlinks)
            with
            | Error failure -> Error failure
            | Ok rootHandle ->
                use rootHandle = rootHandle

                let flags =
                    OpenFlags.closeOnExec
                    ||| OpenFlags.nonBlocking
                    ||| (if directory then OpenFlags.directory else 0UL)

                match
                    openHandle
                        (int (rootHandle.DangerousGetHandle()))
                        (Path.GetRelativePath(root, path))
                        flags
                        (beneath ||| noSymlinks ||| noMagicLinks)
                with
                | Error failure -> Error failure
                | Ok handle ->
                    match kind handle with
                    | Ok found when found = (if directory then 0x4000us else 0x8000us) -> Ok handle
                    | outcome ->
                        handle.Dispose()

                        match outcome with
                        | Error failure -> Error failure
                        | Ok _ -> Error BeneathFailure.NotRegularFile

/// Oversized lines drain by default so the next read starts at a frame boundary.
/// With drainOversizedLine=false, the caller must stop reading after overflow.
type internal BoundedLineReader(stream: Stream, maximumBytes: int, ?drainOversizedLine: bool) =
    let buffer = Array.zeroCreate<byte> 4096
    let mutable offset = 0
    let mutable available = 0
    let utf8 = UTF8Encoding(false, true)
    let drainOversizedLine = defaultArg drainOversizedLine true

    do
        if maximumBytes < 1 then
            invalidArg "maximumBytes" "Expected a positive line limit."

    member _.Read(cancellation: CancellationToken) =
        task {
            use line = new MemoryStream()
            let mutable finished = false
            let mutable eof = false
            let mutable overflow = false

            while not finished do
                if offset = available then
                    let! count = stream.ReadAsync(buffer.AsMemory(), cancellation)
                    offset <- 0
                    available <- count

                    if count = 0 then
                        eof <- true
                        finished <- true

                if not finished then
                    let value = buffer[offset]
                    offset <- offset + 1

                    if value = 10uy then
                        finished <- true
                    elif line.Length < int64 maximumBytes then
                        line.WriteByte value
                    else
                        overflow <- true

                        if not drainOversizedLine then
                            finished <- true

            if eof && line.Length = 0L && not overflow then
                return None
            elif overflow then
                return Some(Error "Input line exceeds its byte limit.")
            else
                try
                    let decoded = utf8.GetString(line.ToArray())

                    let text =
                        if not eof && decoded.EndsWith('\r') then
                            decoded[.. decoded.Length - 2]
                        else
                            decoded

                    return Some(Ok text)
                with :? DecoderFallbackException ->
                    return Some(Error "Input line is not valid UTF-8.")
        }
