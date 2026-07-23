namespace Galatea.App

open System
open System.Buffers.Binary
open System.IO
open System.Runtime.InteropServices
open Galatea.Core

// Content-addressed blob store for input media. The address covers media type and bytes together, so a BlobRef is
// a verifiable typed capability rather than an untrusted label attached to raw bytes.
module FileBlobStore =

    [<DllImport("libc", EntryPoint = "open", SetLastError = true)>]
    extern int private openDirectory(string path, int flags)

    [<DllImport("libc", EntryPoint = "fsync", SetLastError = true)>]
    extern int private fsyncDirectory(int fd)

    [<DllImport("libc", EntryPoint = "close", SetLastError = true)>]
    extern int private closeDirectory(int fd)

    [<DllImport("kernel32.dll", EntryPoint = "MoveFileExW", CharSet = CharSet.Unicode, SetLastError = true)>]
    extern bool private moveFileDurable(string source, string target, int flags)

    [<Literal>]
    let private replaceExisting = 0x1

    [<Literal>]
    let private writeThrough = 0x8

    let private blobDir (dir: string) = Path.Combine(dir, "blobs")

    let private magic = Text.Encoding.ASCII.GetBytes "GALATEA-BLOB\000"

    let private envelope (mediaType: string) (bytes: byte[]) =
        let media = Utf8.encode mediaType

        if String.IsNullOrWhiteSpace mediaType || media.Length > 1024 then
            invalidArg "mediaType" "blob media type must contain 1-1024 UTF-8 bytes"

        let encoded =
            Array.zeroCreate<byte> (magic.Length + 4 + media.Length + bytes.Length)

        Buffer.BlockCopy(magic, 0, encoded, 0, magic.Length)
        BinaryPrimitives.WriteInt32LittleEndian(encoded.AsSpan(magic.Length, 4), media.Length)
        Buffer.BlockCopy(media, 0, encoded, magic.Length + 4, media.Length)
        Buffer.BlockCopy(bytes, 0, encoded, magic.Length + 4 + media.Length, bytes.Length)
        encoded

    let private decode (encoded: byte[]) =
        if
            encoded.Length < magic.Length + 4
            || not (encoded.AsSpan(0, magic.Length).SequenceEqual magic)
        then
            raise (InvalidDataException "blob envelope is invalid")

        let mediaLength =
            BinaryPrimitives.ReadInt32LittleEndian(encoded.AsSpan(magic.Length, 4))

        let contentOffset = magic.Length + 4 + mediaLength

        if mediaLength < 1 || mediaLength > 1024 || contentOffset > encoded.Length then
            raise (InvalidDataException "blob envelope media type is invalid")

        let mediaType =
            try
                Utf8.decode encoded.[magic.Length + 4 .. contentOffset - 1]
            with :? Text.DecoderFallbackException as error ->
                raise (InvalidDataException("blob envelope media type is not valid UTF-8", error))

        let bytes = encoded.[contentOffset..]
        mediaType, bytes

    let private hashOf (encoded: byte[]) = Format.sha256Hex encoded

    let private sameBytes (path: string) (bytes: byte[]) =
        if not (File.Exists path) then
            false
        else
            try
                let info = FileInfo path

                if info.Length <> int64 bytes.Length then
                    false
                else
                    use fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)
                    let buffer = Array.zeroCreate<byte> 81920
                    let mutable offset = 0
                    let mutable same = true

                    while same && offset < bytes.Length do
                        let wanted = min buffer.Length (bytes.Length - offset)
                        let read = fs.Read(buffer, 0, wanted)

                        if
                            read <> wanted
                            || not (buffer.AsSpan(0, read).SequenceEqual(bytes.AsSpan(offset, read)))
                        then
                            same <- false
                        else
                            offset <- offset + read

                    same && offset = bytes.Length
            with
            | :? IOException
            | :? UnauthorizedAccessException -> false

    let private syncDirectory (dir: string) =
        if not (OperatingSystem.IsWindows()) then
            let descriptor = openDirectory (dir, 0)

            if descriptor < 0 then
                raise (ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "could not open blob directory"))

            try
                if fsyncDirectory descriptor <> 0 then
                    raise (ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "could not flush blob directory"))
            finally
                closeDirectory descriptor |> ignore

    let private promoteDurable source target =
        if OperatingSystem.IsWindows() then
            let rec attempt (remaining: int) (delayMs: int) =
                if moveFileDurable (source, target, replaceExisting ||| writeThrough) then
                    ()
                else
                    let code = Marshal.GetLastWin32Error()

                    if remaining > 0 && (code = 32 || code = 33) then
                        Threading.Thread.Sleep delayMs
                        attempt (remaining - 1) (min 100 (delayMs * 2))
                    else
                        raise (ComponentModel.Win32Exception(code, "could not promote durable blob"))

            attempt 8 10
        else
            AtomicFile.replace source target
            syncDirectory (Path.GetDirectoryName target)

    let private writeDurable (dir: string) (path: string) (bytes: byte[]) =
        let tmp =
            Path.Combine(dir, "." + Path.GetFileName path + "." + Guid.NewGuid().ToString "N" + ".tmp")

        try
            let writeTemp () =
                use fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None)
                fs.Write(bytes, 0, bytes.Length)
                fs.Flush true

            writeTemp ()
            promoteDurable tmp path
        with _ ->
            if File.Exists tmp then
                try
                    File.Delete tmp
                with _ ->
                    ()

            reraise ()

    let create (dir: string) : BlobStore =
        let blobs = blobDir dir
        Directory.CreateDirectory blobs |> ignore

        let find hash =
            task {
                if not (Format.isSha256Hex hash) then
                    return None
                else
                    let path = Path.Combine(blobs, hash)

                    if not (File.Exists path) then
                        return None
                    else
                        let encoded = File.ReadAllBytes path

                        if hashOf encoded <> hash then
                            raise (InvalidDataException "blob content does not match its address")

                        let mediaType, bytes = decode encoded

                        return
                            Some(
                                { hash = hash
                                  mediaType = mediaType
                                  byteLength = int64 bytes.Length },
                                bytes
                            )
            }

        { put =
            fun mediaType bytes ->
                task {
                    let encoded = envelope mediaType bytes
                    let hash = hashOf encoded
                    let path = Path.Combine(blobs, hash)

                    if not (sameBytes path encoded) then
                        writeDurable blobs path encoded

                    return
                        { hash = hash
                          mediaType = mediaType
                          byteLength = int64 bytes.Length }
                }
          find = find
          get =
            fun requested ->
                task {
                    match! find requested.hash with
                    | None -> return None
                    | Some(actual, bytes) when actual = requested -> return Some bytes
                    | Some _ -> return raise (InvalidDataException "blob reference does not match stored content")
                } }
