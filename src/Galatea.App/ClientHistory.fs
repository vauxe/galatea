namespace Galatea.App

open System
open System.Text.Json
open Galatea.Core
open Galatea.Runtime
open Galatea.Protocol

module internal ClientHistory =

    let private recordId (identity: string) =
        match identity.Split(':') with
        | parts when parts[0] = "stream" ->
            if parts.Length < 2 then
                invalidOp "Record identity is malformed."

            "observation:" + parts[1]
        | parts when parts[0] = "reply" -> "observation:" + parts[1]
        | _ -> identity

    let private contentReference (store: Store) session digest =
        let digest = ContentDigest.tryParse digest |> Failures.require

        if not (store.CanReadContent(session, digest) |> Failures.require) then
            invalidOp "Content is unavailable to this Session."

        store.ContentReference digest
        |> Failures.require
        |> Option.defaultWith (fun () -> invalidOp "Content is unavailable to this Session.")

    let private contentBytes (store: Store) session digest offset maximum =
        let reference = contentReference store session digest

        if offset < 0L || maximum < 1 || maximum > 16_384 then
            invalidOp "Content read bounds are invalid."

        let bytes =
            store.ReadContent(reference, offset, maximum, 16_384) |> Failures.require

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

        page

    let private recordText (store: Store) session identity entry field offset maximum =
        let selected =
            store.ConversationRecord(session, recordId identity)
            |> Failures.require
            |> Option.defaultWith (fun () -> invalidOp "Conversation record is unavailable.")
            |> ClientPresentation.conversationEntry session entry
            |> Option.defaultWith (fun () -> invalidOp "Conversation entry is unavailable.")

        let readReference (part: Galatea.Protocol.HistoryPart) offset count =
            let reference =
                part.digest
                |> Option.defaultWith (fun () -> invalidOp "Content digest is missing.")
                |> contentReference store session

            if part.byte_length <> Some(ExactContentRef.byteLength reference) then
                invalidOp "Retained content length does not match the record."

            store.ReadContent(reference, offset, count, 16_384) |> Failures.require

        ClientPresentation.recordText readReference selected field offset maximum


    let private conversation (store: Store) session query anchor identity cursor size after through =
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
                payload
            elif page.entries.Length > 1 then
                fit (page.Take(max 1 (page.entries.Length / 2)))
            else
                let compact = entries |> List.map ClientPresentation.compactConversation |> encode

                if not (fits compact) then
                    invalidOp "Conversation record cannot fit within the notification limit."

                compact

        store.ConversationPage(
            session,
            query,
            Option.map (fun value -> (recordId value).Split(':') |> Array.last) anchor,
            Option.map (fun (value: string) -> value.Split(':') |> Array.last) identity,
            cursor,
            size,
            ?after = after,
            ?through = through
        )
        |> Failures.require
        |> fit

    let read (store: Store) (request: HistoryRead) =
        let session = SessionId.tryParse request.session |> Failures.require

        if (store.Session session |> Failures.require).IsNone then
            invalidOp "Session is unavailable."

        match request.view with
        | HistoryReadView.ContentBytes(digest, range) ->
            contentBytes store session digest range.offset range.maximumBytes
            |> HistoryReply.ContentBytes
        | HistoryReadView.RecordText(record, entry, field, range) ->
            recordText store session record entry field range.offset range.maximumBytes
            |> HistoryReply.RecordText
        | HistoryReadView.Conversation query ->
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
            |> HistoryReply.Conversation
