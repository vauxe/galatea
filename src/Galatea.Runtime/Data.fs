namespace Galatea.Runtime

open System
open System.Globalization
open System.Security.Cryptography
open Galatea.Core
open Microsoft.Data.Sqlite

module internal Canonical =

    let eventKindText =
        function
        | EventKind.Input -> "input"
        | EventKind.Startup -> "startup"
        | EventKind.Reminder -> "reminder"
        | EventKind.OperationChange -> "operation_change"
        | EventKind.Continuation -> "continuation"

    let private appendText (hash: IncrementalHash) (value: string) =
        let bytes = Utf8.encode value
        let length = bytes.LongLength.ToString(CultureInfo.InvariantCulture) + ":"
        hash.AppendData(Utf8.encode length)
        hash.AppendData bytes

    let digest (write: IncrementalHash -> unit) =
        use hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256)
        write hash
        hash.GetHashAndReset() |> Convert.ToHexString |> _.ToLowerInvariant()

    let appendOptional hash =
        function
        | None -> appendText hash "none"
        | Some value ->
            appendText hash "some"
            appendText hash value

    let appendContent (hash: IncrementalHash) content =
        appendText hash "agent-content-v1"
        appendText hash ((List.length content).ToString(CultureInfo.InvariantCulture))

        for part in content do
            match part with
            | AgentContent.Text text ->
                appendText hash "text"
                appendText hash (ExactText.value text)
            | AgentContent.Media reference
            | AgentContent.Reference reference ->
                appendText
                    hash
                    (match part with
                     | AgentContent.Media _ -> "media"
                     | _ -> "reference")

                appendText hash (ContentDigest.toText (ExactContentRef.digest reference))
                appendText hash (ExactContentRef.mediaType reference)
                appendText hash (ExactContentRef.byteLength reference |> _.ToString(CultureInfo.InvariantCulture))

                ExactContentRef.preview reference
                |> Option.map ExactText.value
                |> appendOptional hash

    let contentId content =
        digest (fun hash -> appendContent hash content)

    let private appendPrincipal hash source =
        match EventSource.authenticatedPrincipal source with
        | None ->
            appendText hash "none"
            appendText hash "none"
        | Some principal ->
            appendText hash (AuthenticatedPrincipal.identity principal)
            appendText hash (AuthenticatedPrincipal.assurance principal)

    let payloadDigest thread source replyDestination kind contentId =
        digest (fun hash ->
            appendText hash "event-payload-v1"
            appendText hash (ThreadId.toText thread)
            appendText hash (EventSource.adapter source)
            appendText hash (EventSource.channel source)
            appendPrincipal hash source
            appendText hash (EventSource.adapter replyDestination)
            appendText hash (EventSource.channel replyDestination)
            appendPrincipal hash replyDestination
            appendText hash (eventKindText kind)
            appendText hash contentId)

    let scopeDigest agent source upstream =
        digest (fun hash ->
            appendText hash "admission-scope-v1"
            appendText hash (AgentId.toText agent)
            appendText hash (EventSource.adapter source)
            appendText hash (EventSource.channel source)

            EventSource.authenticatedPrincipal source
            |> Option.map AuthenticatedPrincipal.identity
            |> Option.defaultValue ""
            |> appendText hash

            appendText hash upstream)

    let modelCallIdentity eventId (attemptNumber: int64) =
        "call_"
        + digest (fun hash ->
            appendText hash "model-call-v1"
            appendText hash (EventId.toText eventId)
            appendText hash (attemptNumber.ToString(CultureInfo.InvariantCulture)))

module internal Rows =

    let parameter (command: SqliteCommand) name value =
        command.Parameters.AddWithValue(name, value) |> ignore

    let execute (connection: SqliteConnection) (transaction: SqliteTransaction) sql parameters =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- sql

        for name, value in parameters do
            parameter command name value

        command.ExecuteNonQuery()

    let scalarInt64 (connection: SqliteConnection) (transaction: SqliteTransaction) sql parameters =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- sql

        for name, value in parameters do
            parameter command name value

        command.ExecuteScalar() |> Convert.ToInt64

    let private contentExists connection transaction contentId =
        (scalarInt64
            connection
            transaction
            "SELECT EXISTS(SELECT 1 FROM content_values WHERE content_id = @content_id);"
            [ "@content_id", contentId ]) = 1L

    let private exactText maximumBytes value =
        ExactText.tryCreate maximumBytes value
        |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid stored exact text: %A" failure))

    let loadContent connection transaction limits contentId =
        if not (contentExists connection transaction contentId) then
            invalidOp "stored content value is missing"

        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT p.part_index, p.kind, p.text_value, p.text_utf8_bytes, p.digest, o.media_type, o.byte_length, p.preview, p.preview_utf8_bytes FROM content_parts p LEFT JOIN content_objects o ON o.digest = p.digest WHERE p.content_id = @content_id ORDER BY p.part_index;"

        parameter command "@content_id" contentId
        use reader = command.ExecuteReader()
        let parts = ResizeArray<AgentContent>()
        let mutable expectedIndex = 0L

        while reader.Read() do
            if reader.GetInt64(0) <> expectedIndex then
                invalidOp "stored content part indexes are not contiguous"

            expectedIndex <- expectedIndex + 1L

            match reader.GetString(1) with
            | "text" ->
                let byteLength = reader.GetInt64(3)

                if byteLength > limits.maxInlineUtf8Bytes then
                    invalidOp "stored inline content exceeds the supplied read limit"

                let text = exactText byteLength (reader.GetString(2))

                if ExactText.utf8ByteLength text <> byteLength then
                    invalidOp "stored inline content length is inconsistent"

                parts.Add(AgentContent.Text text)
            | "media"
            | "reference" as kind ->
                if reader.IsDBNull(4) || reader.IsDBNull(5) || reader.IsDBNull(6) then
                    invalidOp "stored referenced content is missing catalog metadata"

                let digest =
                    ContentDigest.tryParse (reader.GetString(4))
                    |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid stored digest: %A" failure))

                let preview =
                    if reader.IsDBNull(7) then
                        None
                    else
                        let byteLength = reader.GetInt64(8)

                        if byteLength > limits.maxPreviewUtf8Bytes then
                            invalidOp "stored preview exceeds the supplied read limit"

                        let value = exactText byteLength (reader.GetString(7))

                        if ExactText.utf8ByteLength value <> byteLength then
                            invalidOp "stored preview length is inconsistent"

                        Some value

                let reference =
                    ExactContentRef.tryCreate digest (reader.GetString(5)) (reader.GetInt64(6)) preview
                    |> Result.defaultWith (fun failure ->
                        invalidOp (sprintf "invalid stored content reference: %A" failure))

                parts.Add(
                    if String.Equals(kind, "media", StringComparison.Ordinal) then
                        AgentContent.Media reference
                    else
                        AgentContent.Reference reference
                )
            | kind -> invalidOp (sprintf "unknown stored content kind %s" kind)

        let result = List.ofSeq parts

        AgentContent.validate limits result
        |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid stored content aggregate: %A" failure))

        if not (String.Equals(Canonical.contentId result, contentId, StringComparison.Ordinal)) then
            invalidOp "stored content does not match its content identity"

        result

    let insertContent connection transaction limits contentId content =
        if contentExists connection transaction contentId then
            let stored = loadContent connection transaction limits contentId

            if stored <> content then
                invalidOp "a stored content digest names different content"
        else
            execute
                connection
                transaction
                "INSERT INTO content_values(content_id) VALUES (@content_id);"
                [ "@content_id", contentId ]
            |> ignore

            content
            |> List.iteri (fun index part ->
                let kind, text, textBytes, digest, preview, previewBytes =
                    match part with
                    | AgentContent.Text value ->
                        "text",
                        box (ExactText.value value),
                        box (ExactText.utf8ByteLength value),
                        box DBNull.Value,
                        box DBNull.Value,
                        box DBNull.Value
                    | AgentContent.Media reference
                    | AgentContent.Reference reference ->
                        let kind =
                            match part with
                            | AgentContent.Media _ -> "media"
                            | _ -> "reference"

                        let preview = ExactContentRef.preview reference

                        let previewValue, previewLength =
                            match preview with
                            | None -> box DBNull.Value, box DBNull.Value
                            | Some value -> box (ExactText.value value), box (ExactText.utf8ByteLength value)

                        kind,
                        box DBNull.Value,
                        box DBNull.Value,
                        box (ContentDigest.toText (ExactContentRef.digest reference)),
                        previewValue,
                        previewLength

                execute
                    connection
                    transaction
                    "INSERT INTO content_parts(content_id, part_index, kind, text_value, text_utf8_bytes, digest, preview, preview_utf8_bytes) VALUES (@content_id, @part_index, @kind, @text_value, @text_utf8_bytes, @digest, @preview, @preview_utf8_bytes);"
                    [ "@content_id", box contentId
                      "@part_index", box index
                      "@kind", box kind
                      "@text_value", text
                      "@text_utf8_bytes", textBytes
                      "@digest", digest
                      "@preview", preview
                      "@preview_utf8_bytes", previewBytes ]
                |> ignore)
