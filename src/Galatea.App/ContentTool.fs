namespace Galatea.App

open System
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open Galatea.Core
open Galatea.Runtime

/// Shape of the `open` arguments. Field names are the JSON member names.
module ContentArguments =
    type Open =
        { digest: string option
          entry_id: string option
          part: int64 option
          offset: int64 option
          max_bytes: int64 option }


/// Read evidence retained in the single-user store.
module internal ContentTool =
    let private validate (dto: ContentArguments.Open) =
        let offset = Option.defaultValue 0L dto.offset
        let count = Option.defaultValue 16_384L dto.max_bytes

        if offset < 0L then
            Error "$.offset must be nonnegative."
        elif count < 1L || count > 262_144L then
            Error "$.max_bytes is outside the read limit."
        elif dto.part.IsSome && dto.entry_id.IsNone then
            Error "$.part requires $.entry_id."
        elif Option.exists (fun part -> part < 0L) dto.part then
            Error "$.part must be nonnegative."
        elif dto.digest.IsSome = dto.entry_id.IsSome then
            Error "Specify exactly one of $.digest or $.entry_id."
        else
            Ok(dto, offset, count)

    let private parse (arguments: ExactText) =
        StrictJson.decode<ContentArguments.Open> (ExactText.value arguments)
        |> Result.bind validate

    let declaration =
        ToolContracts.declaration
            "open"
            "Read retained content from any Session by digest or entry_id. Entry reads without part return bounded part metadata. Use next_read to continue the original source. This tool cannot read filesystem paths; use shell for workspace files."
            """{"type":"object","properties":{"digest":{"type":"string"},"entry_id":{"type":"string"},"part":{"type":"integer","minimum":0},"offset":{"type":"integer","minimum":0},"max_bytes":{"type":"integer","minimum":1,"maximum":262144}},"additionalProperties":false}"""

    let create contentLimits (store: Store) =
        let body text =
            Content.text contentLimits text |> Result.defaultWith invalidOp

        let problem text = Problem.create (body text)
        let json value = body (JsonSerializer.Serialize value)

        let returned value = CallOutcome.Returned(Some(json value))

        let nextRead (source: JsonObject) (offset: int64) (count: int64) =
            source["offset"] <- JsonValue.Create offset
            source["max_bytes"] <- JsonValue.Create count
            source

        let observed (source: JsonObject) count rangeStart fileLength mediaType (bytes: byte[]) =
            let digest = ContentDigest.compute bytes

            let text =
                try
                    Some(Utf8.decode bytes)
                with :? Text.DecoderFallbackException ->
                    None

            let retained =
                store.RetainContent(contentLimits.maxReferencedBytes, mediaType, None, bytes)

            let preview = text |> Option.map (ContentPreview.text 8192L)

            let metadata = source.DeepClone().AsObject()

            let range =
                JsonSerializer.SerializeToNode
                    {| digest = ContentDigest.toText digest
                       byte_length = bytes.LongLength
                       media_type = mediaType
                       offset = rangeStart
                       end_offset = rangeStart + bytes.LongLength
                       file_byte_length = fileLength
                       complete = rangeStart + bytes.LongLength = fileLength
                       next_read =
                        if rangeStart + bytes.LongLength < fileLength then
                            Some(nextRead source (rangeStart + bytes.LongLength) count)
                        else
                            None
                       text = preview
                       text_truncated = text |> Option.exists (fun value -> int64 (Utf8.byteCount value) > 8192L)
                       available = Result.isOk retained
                       problem =
                        match retained with
                        | Ok _ -> None
                        | Error _ -> Some "The read returned, but its content could not be retained." |}
                |> nonNull
                |> _.AsObject()

            for field in range do
                metadata[field.Key] <-
                    match field.Value with
                    | null -> null
                    | value -> value.DeepClone()

            let reference =
                match retained with
                | Ok reference -> reference
                | Error _ -> store.CaptureContent(contentLimits, mediaType, bytes)

            let part =
                if
                    rangeStart = 0L
                    && bytes.LongLength = fileLength
                    && mediaType.StartsWith("image/", StringComparison.Ordinal)
                    && Result.isOk retained
                then
                    ContentPart.Media reference
                else
                    ContentPart.Reference reference

            AgentContent.tryCreate contentLimits (AgentContent.parts (json metadata) @ [ part ])
            |> Result.mapError _.Message
            |> Result.defaultWith invalidOp
            |> Some
            |> CallOutcome.Returned

        let read (dto: ContentArguments.Open, offset: int64, count: int64) =
            match dto.digest, dto.entry_id with
            | Some digest, None ->
                let parsedDigest =
                    ContentDigest.tryParse digest
                    |> Result.mapError _.Message
                    |> Result.defaultWith invalidOp

                let reference =
                    store.ContentReference parsedDigest
                    |> Result.defaultWith invalidOp
                    |> Option.defaultWith (fun () -> invalidOp "Content is unavailable.")

                let bytes =
                    store.ReadContent(reference, offset, int count, 262_144)
                    |> Result.defaultWith invalidOp

                observed
                    (JsonSerializer.SerializeToNode {| digest = digest |} |> nonNull |> _.AsObject())
                    count
                    offset
                    (ExactContentRef.byteLength reference)
                    (ExactContentRef.mediaType reference)
                    bytes
            | None, Some identity ->
                let parts = store.RetainedEntryParts(identity) |> Result.defaultWith invalidOp

                let length =
                    function
                    | ContentPart.Text value -> int64 (Utf8.byteCount (ExactText.value value))
                    | ContentPart.Image(reference, _)
                    | ContentPart.Media reference
                    | ContentPart.Reference reference -> ExactContentRef.byteLength reference

                let part = Option.defaultValue -1L dto.part

                if part < -1L || part >= int64 parts.Length then
                    invalidOp "Entry part is outside the retained content."

                if part = -1L then
                    let metadata =
                        parts
                        |> List.truncate 32
                        |> List.mapi (fun index value ->
                            let media =
                                match value with
                                | ContentPart.Text _ -> "text/plain; charset=utf-8"
                                | ContentPart.Image(reference, _)
                                | ContentPart.Media reference
                                | ContentPart.Reference reference -> ExactContentRef.mediaType reference

                            {| part = index
                               byte_length = length value
                               media_type = media |})

                    returned
                        {| entry_id = identity
                           available = true
                           part_count = parts.Length
                           parts = metadata |}
                else
                    let selected = parts[int part]
                    let total = length selected

                    if offset < 0L || offset > total then
                        invalidOp "Entry range is outside the retained part."

                    let bytes, media =
                        match selected with
                        | ContentPart.Text value ->
                            let all = Utf8.encode (ExactText.value value)

                            all |> Array.skip (int offset) |> Array.truncate (int count), "text/plain; charset=utf-8"
                        | ContentPart.Image(reference, _)
                        | ContentPart.Media reference
                        | ContentPart.Reference reference ->
                            store.ReadContent(reference, offset, int count, 262_144)
                            |> Result.defaultWith invalidOp,
                            ExactContentRef.mediaType reference

                    observed
                        (JsonSerializer.SerializeToNode {| entry_id = identity; part = part |}
                         |> nonNull
                         |> _.AsObject())
                        count
                        offset
                        total
                        media
                        bytes
            | _ -> invalidOp "Specify exactly one of digest or entry_id."

        { declaration = declaration
          resources = ((fun _ _ -> Ok(CallResources.execution None)))

          execute =
            fun _ call cancellation ->
                task {
                    cancellation.ThrowIfCancellationRequested()

                    try
                        match parse call.arguments with
                        | Ok request -> return read request
                        | Error message -> return CallOutcome.Refused(problem message)
                    with
                    | :? OperationCanceledException -> return raise (OperationCanceledException(cancellation))
                    | :? StoreFailure as failure -> return raise failure
                    | :? InvalidOperationException as failure -> return CallOutcome.Refused(problem failure.Message)
                } }
