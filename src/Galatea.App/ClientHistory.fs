namespace Galatea.App

open System
open System.Text.Json
open Galatea.Core
open Galatea.Runtime
open Galatea.Protocol
open ResultWorkflow

module internal ClientHistory =

    let private contentReference (store: Store) digest =
        result {
            let! digest = ContentDigest.tryParse digest |> Result.mapError _.Message
            let! reference = store.ContentReference digest
            return! reference |> ofOption "Content is unavailable."
        }

    let private contentBytes (store: Store) digest offset maximum =
        result {
            let! reference = contentReference store digest

            do! check (offset >= 0L && maximum >= 1 && maximum <= 16_384) "Content read bounds are invalid."

            let! bytes = store.ReadContent(reference, offset, maximum, 16_384)

            let decode bytes =
                try
                    Some(Utf8.decode bytes)
                with :? Text.DecoderFallbackException ->
                    None

            let rec align count =
                let page = bytes[.. count - 1]
                let text = decode page

                if
                    text.IsSome
                    || count <= max 1 (bytes.Length - 3)
                    || offset + int64 bytes.Length = ExactContentRef.byteLength reference
                then
                    // An arbitrary byte range may contain invalid UTF-8, even after trimming.
                    if text.IsSome then page, text else bytes, None
                else
                    align (count - 1)

            let page, text = align bytes.Length
            let ending = offset + int64 page.Length

            let page: ContentSlice =
                { digest = ContentDigest.toText (ExactContentRef.digest reference)
                  media_type = ExactContentRef.mediaType reference
                  byte_length = ExactContentRef.byteLength reference
                  range_start = offset
                  range_end = ending
                  complete = ending = ExactContentRef.byteLength reference
                  text = text
                  base64 = Convert.ToBase64String page }

            return page
        }

    let private recordText (store: Store) summarize session (identity: RecordId) entry field offset maximum =
        result {
            let! record = store.ConversationRecord(identity.value, session = session)
            let! record = record |> ofOption "Conversation record is unavailable."

            let! selected =
                ClientProjection.conversationEntry summarize session entry record
                |> ofOption "Conversation entry is unavailable."

            let readReference (part: Galatea.Protocol.HistoryPart) offset count =
                result {
                    let! digest = part.digest |> ofOption "Content digest is missing."
                    let! reference = contentReference store digest

                    do!
                        check
                            (part.byte_length = Some(ExactContentRef.byteLength reference))
                            "Retained content length does not match the record."

                    return! store.ReadContent(reference, offset, count, 16_384)
                }

            return! ClientProjection.recordText readReference selected field offset maximum
        }

    let private conversation
        (store: Store)
        summarize
        session
        query
        (anchor: RecordId option)
        (identity: RecordId option)
        cursor
        size
        after
        through
        =
        let rec fit (page: ConversationPage) =
            let entries =
                page.entries
                |> List.collect (ClientProjection.conversationEntries summarize session (Option.isSome identity))

            let encode entries =
                { snapshot = Some page.snapshot
                  entries = entries
                  cursor = page.continuation }
                : HistoryPage

            let fits (payload: HistoryPage) =
                Utf8.byteCount ((HostJson.serializeToElement payload).GetRawText()) <= 900_000

            let payload = encode entries

            if fits payload then
                Ok payload
            elif page.entries.Length > 1 then
                fit (page.Take(max 1 (page.entries.Length / 2)))
            else
                let compact = entries |> List.map ClientProjection.compactConversation |> encode

                if fits compact then
                    Ok compact
                else
                    Error "Conversation record cannot fit within the notification limit."

        store.ConversationPage(
            session,
            query,
            anchor |> Option.map _.value,
            identity |> Option.map _.value,
            cursor,
            size,
            ?after = after,
            ?through = through
        )
        |> Result.bind fit

    let read (store: Store) summarize (request: HistoryRead) =
        result {
            let! session = SessionId.tryParse request.session |> Result.mapError _.Message
            let! retained = store.Session session
            do! check retained.IsSome "Session is unavailable."

            match request.view with
            | HistoryReadView.InputDraft identity ->
                let! inputId = EntryId.tryParse identity.value |> Result.mapError _.Message
                use _captureScope = store.BeginContentCapture()
                let! input = store.RewindInput(session, inputId)
                let parts = AgentContent.parts input.content

                do!
                    check
                        (parts
                         |> List.forall (function
                             | ContentPart.Image _ -> false
                             | _ -> true))
                        "This input contains prepared image data that cannot be restored to the composer."

                let references =
                    parts
                    |> List.choose (function
                        | ContentPart.Reference reference
                        | ContentPart.Media reference -> Some reference
                        | _ -> None)

                do!
                    check
                        (references.Length <= 128
                         && (references |> List.sumBy ExactContentRef.byteLength) <= 64L * 1024L * 1024L)
                        "Original attachments exceed the pending capture limit."

                let! captures =
                    references
                    |> traverse (fun reference ->
                        result {
                            let digest = ExactContentRef.digest reference |> ContentDigest.toText
                            // A bounded range read also verifies the retained file's length and digest.
                            do! store.ReadContent(reference, 0L, 1, 1) |> Result.map ignore

                            let! token =
                                store.IssueCapture(
                                    Some session,
                                    retained.Value.binding.workingDirectory,
                                    digest,
                                    ExactContentRef.byteLength reference
                                )

                            return
                                { token = token
                                  digest = digest
                                  media_type = ExactContentRef.mediaType reference
                                  byte_length = ExactContentRef.byteLength reference
                                  preview = ExactContentRef.preview reference |> Option.map ExactText.value
                                  preview_truncated = (ExactContentRef.preview reference).IsSome
                                  origin =
                                    CaptureOrigin.Text
                                        { kind = CaptureKind.Message
                                          id = identity.value
                                          version = Some digest
                                          path = None
                                          baseVersion = None
                                          target = None
                                          rangeStart = None
                                          rangeEnd = None } }
                        })

                let text =
                    parts
                    |> List.choose (function
                        | ContentPart.Text text -> Some(ExactText.value text)
                        | _ -> None)
                    |> String.concat ""

                let reply =
                    HistoryReply.InputDraft
                        { input = identity.value
                          text = text
                          references = captures }

                do!
                    check
                        (Utf8.byteCount ((HistoryReply.encode reply).ToJsonString()) <= 900_000)
                        "Original input exceeds the editable response limit."

                return reply
            | HistoryReadView.ContentBytes(digest, range) ->
                return!
                    contentBytes store digest range.offset range.maximumBytes
                    |> Result.map HistoryReply.ContentBytes
            | HistoryReadView.RecordText(record, entry, field, range) ->
                return!
                    recordText store summarize session record entry field range.offset range.maximumBytes
                    |> Result.map HistoryReply.RecordText
            | HistoryReadView.Conversation query ->
                return!
                    conversation
                        store
                        summarize
                        session
                        query.query
                        query.around
                        query.record
                        query.cursor
                        query.pageSize
                        query.after
                        query.through
                    |> Result.map HistoryReply.Conversation
        }
