namespace Galatea.App

open System
open System.Threading.Tasks
open Galatea.Core
open Galatea.App.ProviderProtocol

module ProviderContent =

    let private imageReferenceText blob =
        sprintf "[image %s %s %d]" blob.hash blob.mediaType blob.byteLength

    let private imageBytes (blobs: BlobReader) blob =
        task {
            match! blobs blob with
            | Some bytes -> return bytes
            | None -> return raise (InvalidOperationException "image blob is missing")
        }

    // Verify every referenced blob before provider I/O so the provider receives exact content.
    let validateFrameBlobs (blobs: BlobReader) frame =
        let references =
            frame.system @ (frame.recent |> List.collect _.content)
            |> List.choose (function
                | Image blob -> Some blob
                | Referenced reference -> Some reference.blob
                | Text _ -> None)
            |> Set.ofList

        task {
            for reference in references do
                match! blobs reference with
                | Some _ -> ()
                | None -> return raise (InvalidOperationException "frame references a missing or invalid blob")
        }

    let private representEmpty message =
        if List.isEmpty message.content then
            let text =
                match message.role with
                | User _ -> "(empty input)"
                | Agent -> "(empty reply)"

            { message with content = [ Text text ] }
        else
            message

    // Provider dialects receive the accepted principal in the first text part. Semantic history retains the original
    // content, so sender attribution stays at the wire representation boundary.
    let private prefixSender message =
        match message.role with
        | User principal ->
            let principal = Principal.value principal

            match message.content with
            | Text first :: rest ->
                { message with
                    content = Text(principal + ": " + first) :: rest }
            | content ->
                { message with
                    content = Text(principal + ": ") :: content }
        | Agent -> message

    let prepareMessages = List.map (representEmpty >> prefixSender)

    let textPart text : obj =
        box {| ``type`` = "text"; text = text |} |> nonNull

    let inputTextPart text : obj =
        box
            {| ``type`` = "input_text"
               text = text |}
        |> nonNull

    let openAiImagePart (blobs: BlobReader) blob : Task<obj> =
        task {
            let! bytes = imageBytes blobs blob

            return
                box
                    {| ``type`` = "image_url"
                       image_url = {| url = sprintf "data:%s;base64,%s" blob.mediaType (Convert.ToBase64String bytes) |} |}
                |> nonNull
        }

    let anthropicImagePart (blobs: BlobReader) blob : Task<obj> =
        task {
            let! bytes = imageBytes blobs blob

            return
                box
                    {| ``type`` = "image"
                       source =
                        {| ``type`` = "base64"
                           media_type = blob.mediaType
                           data = Convert.ToBase64String bytes |} |}
                |> nonNull
        }

    let responsesImagePart (blobs: BlobReader) blob : Task<obj> =
        task {
            let! bytes = imageBytes blobs blob

            return
                box
                    {| ``type`` = "input_image"
                       image_url = sprintf "data:%s;base64,%s" blob.mediaType (Convert.ToBase64String bytes) |}
                |> nonNull
        }

    let encodeContentPart textEncoder imageEncoder part : Task<obj[]> =
        task {
            match part with
            | Text text -> return [| textEncoder text |]
            | Referenced reference -> return [| textEncoder (ContentRef.render reference) |]
            | Image image ->
                let! encoded = imageEncoder image
                return [| textEncoder (imageReferenceText image); encoded |]
        }

    let renderContent parts =
        parts
        |> List.map (function
            | Text text -> text
            | Referenced reference -> ContentRef.render reference
            | Image image -> imageReferenceText image)
        |> String.concat ""

    let renderSystem frame =
        let parts = frame.system

        if
            parts
            |> List.exists (function
                | Image _ -> true
                | Text _
                | Referenced _ -> false)
        then
            invalidOp "this provider cannot represent an image in its text-only system field"

        ProviderFormat.renderParts parts

    let cacheKey value =
        Security.Cryptography.SHA256.HashData(Utf8.encode value)
        |> Array.map (fun byte -> byte.ToString "x2")
        |> String.concat ""
        |> fun digest -> digest.Substring(0, 32)
