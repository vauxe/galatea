namespace Galatea.App

open System
open System.Text.Json
open Galatea.Core
open Galatea.Runtime
open Galatea.Protocol
open ResultWorkflow

module internal ClientHistory =

    let private contentReference (store: Store) session digest =
        result {
            let! digest = ContentDigest.tryParse digest |> Result.mapError _.Message
            let! allowed = store.CanReadContent(session, digest)
            do! check allowed "Content is unavailable to this Session."
            let! reference = store.ContentReference digest
            return! reference |> ofOption "Content is unavailable to this Session."
        }

    let private contentBytes (store: Store) session digest offset maximum =
        result {
            let! reference = contentReference store session digest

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

    let private recordText (store: Store) session (identity: RecordId) entry field offset maximum =
        result {
            let! record = store.ConversationRecord(session, identity.value)
            let! record = record |> ofOption "Conversation record is unavailable."

            let! selected =
                ClientPresentation.conversationEntry session entry record
                |> ofOption "Conversation entry is unavailable."

            let readReference (part: Galatea.Protocol.HistoryPart) offset count =
                result {
                    let! digest = part.digest |> ofOption "Content digest is missing."
                    let! reference = contentReference store session digest

                    do!
                        check
                            (part.byte_length = Some(ExactContentRef.byteLength reference))
                            "Retained content length does not match the record."

                    return! store.ReadContent(reference, offset, count, 16_384)
                }

            return! ClientPresentation.recordText readReference selected field offset maximum
        }

    let private conversation
        (store: Store)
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
                |> List.collect (ClientPresentation.conversationEntries session (Option.isSome identity))

            let encode entries =
                { snapshot = Some page.snapshot
                  entries = entries
                  cursor = page.continuation }
                : HistoryPage

            let fits (payload: HistoryPage) =
                Utf8.byteCount ((JsonSerializer.SerializeToElement payload).GetRawText())
                <= 900_000

            let payload = encode entries

            if fits payload then
                Ok payload
            elif page.entries.Length > 1 then
                fit (page.Take(max 1 (page.entries.Length / 2)))
            else
                let compact = entries |> List.map ClientPresentation.compactConversation |> encode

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

    let read (store: Store) (request: HistoryRead) =
        result {
            let! session = SessionId.tryParse request.session |> Result.mapError _.Message
            let! retained = store.Session session
            do! check retained.IsSome "Session is unavailable."

            match request.view with
            | HistoryReadView.ContentBytes(digest, range) ->
                return!
                    contentBytes store session digest range.offset range.maximumBytes
                    |> Result.map HistoryReply.ContentBytes
            | HistoryReadView.RecordText(record, entry, field, range) ->
                return!
                    recordText store session record entry field range.offset range.maximumBytes
                    |> Result.map HistoryReply.RecordText
            | HistoryReadView.Conversation query ->
                return!
                    conversation
                        store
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
