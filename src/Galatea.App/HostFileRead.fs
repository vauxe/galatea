namespace Galatea.App

open System
open System.Buffers
open System.Globalization
open System.IO
open System.Security.Cryptography
open System.Text

module internal HostFileRead =

    open HostFileLocation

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

        // None when the range cannot hold one complete UTF-8 character.
        if ending = start && bytes.Length > 0 then
            None
        else
            let range =
                if start = 0 && ending = bytes.Length then
                    bytes
                else
                    bytes[start .. ending - 1]

            match textView range with
            | Some text -> Some(offset + int64 start, range, Some text)
            | None -> Some(offset, bytes, None)

    let private beneathFailure =
        function
        | BoundedIO.BeneathFailure.Link -> HostFileFailure.LinkNotAllowed
        | BoundedIO.BeneathFailure.Outside -> HostFileFailure.OutsideAuthority
        | BoundedIO.BeneathFailure.Missing -> HostFileFailure.Missing
        | BoundedIO.BeneathFailure.NotRegularFile -> HostFileFailure.NotRegularFile
        | BoundedIO.BeneathFailure.Unavailable errno ->
            HostFileFailure.IoFailure(sprintf "open failed with errno %d" errno)

    /// Linux binds the open to the authority root's descriptor, so a directory replaced by a link
    /// after the lexical checks is still refused. Other platforms check each component, then open
    /// without following a final link.
    let private openFile authority workingDirectory requested =
        if OperatingSystem.IsLinux() then
            match locate authority workingDirectory requested with
            | Error failure -> Error failure
            | Ok(_, path) ->
                match BoundedIO.Beneath.openRead (HostFileAuthority.root authority) path false with
                | Error failure -> error (Some path) (beneathFailure failure)
                | Ok handle ->
                    try
                        Ok(path, new FileStream(handle, FileAccess.Read))
                    with _ ->
                        handle.Dispose()
                        reraise ()
        else
            match resolve authority workingDirectory requested with
            | Error failure -> Error failure
            | Ok path when not (File.Exists path) -> error (Some path) HostFileFailure.Missing
            | Ok path ->
                let attributes = File.GetAttributes path

                if attributes.HasFlag FileAttributes.ReparsePoint then
                    error (Some path) HostFileFailure.LinkNotAllowed
                elif
                    attributes.HasFlag FileAttributes.Directory
                    || attributes.HasFlag FileAttributes.Device
                then
                    error (Some path) HostFileFailure.NotRegularFile
                else
                    Ok(path, BoundedIO.openDirectFile path)

    let private readFile preview (limits: HostFileLimits) authority workingDirectory (request: HostFileReadRequest) =
        let maximum = limits.maximumOpenBytes
        let requested = request.maximumBytes |> Option.defaultValue maximum

        if request.offset < 0L || requested < 1 || requested > maximum then
            error None HostFileFailure.InvalidRequest
        else
            try
                match openFile authority workingDirectory request.path with
                | Error failure -> Error failure
                | Ok(path, input) ->
                    use input = input

                    let view =
                        BoundedIO.readRange input request.offset requested
                        |> Option.bind (fun (fileLength, bytes) ->
                            if preview then
                                previewRange request.offset fileLength bytes
                            else
                                Some(request.offset, bytes, textView bytes)
                            |> Option.map (fun range -> fileLength, range))

                    match view with
                    | None -> error (Some path) HostFileFailure.InvalidRequest
                    | Some(fileLength, (offset, bytes, text)) ->
                        Ok
                            { pathValue = path
                              digestValue = ContentDigest.compute bytes
                              mediaTypeValue = ContentMedia.detect bytes text
                              fileByteLengthValue = fileLength
                              rangeStartValue = offset
                              bytesValue = bytes
                              textValue = text }
            with
            | :? FileNotFoundException
            | :? DirectoryNotFoundException -> error None HostFileFailure.Missing
            | :? UnauthorizedAccessException as failure -> error None (HostFileFailure.IoFailure failure.Message)
            | :? IOException as failure -> error None (HostFileFailure.IoFailure failure.Message)

    let readPath limits authority workingDirectory request =
        readFile false limits authority workingDirectory request

    let previewPath limits authority workingDirectory request =
        readFile true limits authority workingDirectory request
