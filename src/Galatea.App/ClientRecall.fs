namespace Galatea.App

open System
open System.Text.Json
open Galatea.Core
open Galatea.Runtime

module internal ClientRecall =
    let private require =
        function
        | Ok value -> value
        | Error detail -> invalidOp detail

    let private recordId (identity: string) =
        match identity.Split(':') with
        | parts when parts[0] = "stream" ->
            if parts.Length < 3 then
                invalidOp "Record identity is malformed."

            parts[2]
        | parts when List.contains parts[0] [ "input"; "call"; "attempt"; "reply" ] ->
            identity.Substring(identity.IndexOf(':') + 1)
        | _ -> identity

    let private contentReference (store: Store) session digest =
        let digest =
            ContentDigest.tryParse digest |> Result.mapError (sprintf "%A") |> require

        if not (store.CanReadContent(session, digest) |> require) then
            invalidOp "Content is unavailable to this Session."

        store.ContentReference digest
        |> require
        |> Option.defaultWith (fun () -> invalidOp "Content is unavailable to this Session.")

    let private contentBytes (store: Store) session digest offset maximum =
        let reference = contentReference store session digest

        if offset < 0L || maximum < 1 || maximum > 16_384 then
            invalidOp "Content read bounds are invalid."

        let bytes = store.ReadContent(reference, offset, maximum, 16_384) |> require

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

        JsonSerializer.SerializeToElement
            {| digest = ContentDigest.toText (ExactContentRef.digest reference)
               media_type = ExactContentRef.mediaType reference
               byte_length = ExactContentRef.byteLength reference
               range_start = offset
               range_end = ending
               complete = ending = ExactContentRef.byteLength reference
               text = text
               base64 = Convert.ToBase64String page |}

    let private recordText (store: Store) session identity entry field offset maximum =
        let selected =
            store.ConversationRecord(session, recordId identity)
            |> require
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

            store.ReadContent(reference, offset, count, 16_384) |> require

        ClientPresentation.recordText readReference selected field offset maximum
        |> JsonSerializer.SerializeToElement

    let private conversation (store: Store) session query anchor identity cursor size =
        let rec fit (page: ConversationPage) =
            let entries =
                page.entries
                |> List.collect (ClientPresentation.conversationEntries session (Option.isSome identity))

            let encode entries =
                JsonSerializer.SerializeToElement
                    {| snapshot = page.snapshot
                       entries = entries
                       cursor = page.continuation |}

            let fits (payload: JsonElement) =
                Utf8.byteCount (payload.GetRawText()) <= 900_000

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

        store.ConversationPage(session, query, Option.map recordId anchor, identity, cursor, size)
        |> require
        |> fit

    let handle (store: Store) source (request: JsonElement) =
        let text = ProviderJson.optionalString request

        let required name =
            text name |> Option.defaultWith (fun () -> invalidOp (name + " is required."))

        let number name fallback =
            ProviderJson.field request name
            |> Option.map _.GetInt32()
            |> Option.defaultValue fallback

        match text "view" with
        | Some("content_bytes" | "record_text" | "conversation" as view) ->
            let session =
                text "session_id"
                |> Option.orElse (if view = "conversation" then text "session" else None)
                |> Option.defaultWith (fun () -> invalidOp "History reads require session_id.")
                |> SessionId.tryParse
                |> Result.mapError (sprintf "%A")
                |> require

            if (store.Session session |> require).IsNone then
                invalidOp "Session is unavailable."

            match view with
            | "content_bytes" ->
                contentBytes
                    store
                    session
                    (required "digest")
                    (int64 (number "offset" 0))
                    (number "maximum_bytes" 16_384)
            | "record_text" ->
                recordText
                    store
                    session
                    (required "record")
                    (text "entry")
                    (text "field" |> Option.defaultValue "text")
                    (int64 (number "offset" 0))
                    (number "maximum_bytes" 16_384)
            | _ ->
                conversation
                    store
                    session
                    (text "query")
                    (text "around")
                    (text "record")
                    (text "cursor")
                    (number "page_size" 20)
        | _ ->
            let session = ClientControl.resolveSession store source (required "session")
            RecallTool.query store session.id request |> require
