namespace Galatea.App

open System
open System.Globalization
open System.IO
open System.Security.Cryptography
open System.Text
open Galatea.Core

module internal LocalFileOpen =

    open LocalFilePath

    let private mediaType (path: string) text =
        match text with
        | Some _ -> "text/plain; charset=utf-8"
        | None ->
            match
                Path.GetExtension(path)
                |> Option.ofObj
                |> Option.defaultValue ""
                |> _.ToLowerInvariant()
            with
            | ".png" -> "image/png"
            | ".jpg"
            | ".jpeg" -> "image/jpeg"
            | ".gif" -> "image/gif"
            | ".webp" -> "image/webp"
            | _ -> "application/octet-stream"

    let private textView bytes =
        try
            Some(Utf8.decode bytes)
        with :? DecoderFallbackException ->
            None

    let openPath limits authority workingDirectory (request: LocalOpenRequest) =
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

                            let snapshot = Array.copy bytes

                            let digest =
                                ContentDigest.compute (int64 (LocalFileLimits.maximumOpenBytes limits)) snapshot
                                |> Result.defaultWith (fun failure ->
                                    invalidOp (sprintf "captured local bytes have no digest: %A" failure))

                            let text = textView snapshot

                            Ok
                                { pathValue = path
                                  digestValue = digest
                                  mediaTypeValue = mediaType path text
                                  fileByteLengthValue = fileLength
                                  rangeStartValue = request.offset
                                  bytesValue = snapshot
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
