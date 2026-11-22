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

    let readStreamWith maximum overflow (cancellation: CancellationToken) (stream: Stream) finish =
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

            return finish output
        }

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

    let private validateLimit maxBytes =
        if maxBytes <= 0 then
            invalidArg (nameof maxBytes) "the byte limit must be positive"

    let private tooLarge label maxBytes =
        InvalidDataException(sprintf "%s exceeds the configured limit of %d bytes" label maxBytes)

    // A normal Unix FileStream open can wait indefinitely for a FIFO peer. Open non-blocking and optionally
    // refuse a final symlink for direct-entry boundaries.
    let private openUnixFile refuseFinalLink path =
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
            new FileStream(handle, FileAccess.Read)
        with _ ->
            handle.Dispose()
            reraise ()

    let private openFile refuseFinalLink (path: string) =
        let stream =
            if OperatingSystem.IsWindows() then
                new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)
            else
                openUnixFile refuseFinalLink path

        if stream.CanSeek then
            stream
        else
            stream.Dispose()
            raise (NotSupportedException "bounded file input must be seekable")

    let openBoundedFile path = openFile false path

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

/// Oversized lines drain by default so the next read starts at a frame boundary.
/// With drainOversizedLine=false, the caller must stop reading after overflow.
type internal BoundedLineReader(stream: Stream, maximumBytes: int, ?drainOversizedLine: bool) =
    let buffer = Array.zeroCreate<byte> 4096
    let mutable offset = 0
    let mutable available = 0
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
                    let newline = buffer.AsSpan(offset, available - offset).IndexOf(10uy)
                    let count = if newline < 0 then available - offset else newline
                    let retained = min count (maximumBytes - int line.Length)

                    if retained > 0 then
                        line.Write(buffer, offset, retained)

                    overflow <- overflow || retained < count
                    offset <- offset + count

                    if newline >= 0 then
                        offset <- offset + 1
                        finished <- true
                    elif overflow && not drainOversizedLine then
                        finished <- true

            if eof && line.Length = 0L && not overflow then
                return None
            elif overflow then
                return Some(Error "Input line exceeds its byte limit.")
            else
                try
                    let decoded = Utf8.decodeSpan (ReadOnlySpan(line.GetBuffer(), 0, int line.Length))

                    let text =
                        if not eof && decoded.EndsWith('\r') then
                            decoded[.. decoded.Length - 2]
                        else
                            decoded

                    return Some(Ok text)
                with :? DecoderFallbackException ->
                    return Some(Error "Input line is not valid UTF-8.")
        }
