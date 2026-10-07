namespace Galatea.App

open System
open System.Buffers
open System.Globalization
open System.IO
open System.Security.Cryptography
open System.Text
open Galatea.Core

module internal LocalFileOpen =

    open LocalFilePath

    let private textView bytes =
        try
            Some(Utf8.decode bytes)
        with :? DecoderFallbackException ->
            None

    let private previewRange offset fileLength (bytes: byte[]) =
        let mutable start = 0
        let mutable ending = bytes.Length
        let continuation value = value &&& 0xC0uy = 0x80uy

        if offset > 0L then
            while start < min 3 bytes.Length && continuation bytes[start] do
                start <- start + 1

        if offset + int64 ending < fileLength && ending > start then
            let mutable last = ending - 1

            while last > start && continuation bytes[last] do
                last <- last - 1

            let mutable rune = Unchecked.defaultof<Rune>
            let mutable consumed = 0

            if
                Rune.DecodeFromUtf8(ReadOnlySpan(bytes, last, bytes.Length - last), &rune, &consumed) = OperationStatus.NeedMoreData
            then
                ending <- last

        if ending = start && bytes.Length > 0 then
            invalidArg "maximumBytes" "Preview range cannot hold a complete UTF-8 character."

        let range =
            if start = 0 && ending = bytes.Length then
                bytes
            else
                bytes[start .. ending - 1]

        match textView range with
        | Some text -> offset + int64 start, range, Some text
        | None -> offset, bytes, None

    let private readPath preview limits authority workingDirectory (request: LocalOpenRequest) =
        match resolve limits authority workingDirectory request.path with
        | Error failure -> Error failure
        | Ok path ->
            try
                if not (File.Exists path) then
                    error (Some path) LocalFileFailure.Missing
                else
                    let attributes = File.GetAttributes path

                    if attributes.HasFlag FileAttributes.ReparsePoint then
                        error (Some path) LocalFileFailure.LinkNotAllowed
                    elif
                        attributes.HasFlag FileAttributes.Directory
                        || attributes.HasFlag FileAttributes.Device
                    then
                        error (Some path) LocalFileFailure.NotRegularFile
                    else
                        try
                            let maximum = LocalFileLimits.maximumOpenBytes limits
                            let requested = request.maximumBytes |> Option.defaultValue maximum

                            let fileLength, bytes =
                                BoundedIO.readDirectFileRange maximum "local open value" path request.offset requested

                            let offset, bytes, text =
                                if preview then
                                    previewRange request.offset fileLength bytes
                                else
                                    request.offset, bytes, textView bytes

                            Ok
                                { pathValue = path
                                  digestValue = ContentDigest.compute bytes
                                  mediaTypeValue = ContentMedia.detectWithText bytes text
                                  fileByteLengthValue = fileLength
                                  rangeStartValue = offset
                                  bytesValue = bytes
                                  textValue = text }
                        with
                        | :? ArgumentException -> error (Some path) LocalFileFailure.InvalidRequest
                        | :? InvalidDataException -> error (Some path) LocalFileFailure.LimitExceeded
            with
            | :? FileNotFoundException
            | :? DirectoryNotFoundException -> error (Some path) LocalFileFailure.Missing
            | :? UnauthorizedAccessException as failure ->
                error (Some path) (LocalFileFailure.IoFailure failure.Message)
            | :? IOException as failure -> error (Some path) (LocalFileFailure.IoFailure failure.Message)

    let openPath limits authority workingDirectory request =
        readPath false limits authority workingDirectory request

    let previewPath limits authority workingDirectory request =
        readPath true limits authority workingDirectory request
