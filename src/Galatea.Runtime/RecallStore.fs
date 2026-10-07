namespace Galatea.Runtime

open System
open System.Text.Json
open Galatea.Core
open StoreRecords

type RecallFilter =
    { scope: string
      query: string option
      kind: string option
      principal: string option
      identity: string option
      fromTime: int64 option
      untilTime: int64 option }

type RecallEntry =
    { kind: string
      id: string
      position: int64
      recordedAt: int64
      principal: string
      byteLength: int64
      offset: int64
      bytes: byte[]
      available: bool
      metadata: JsonElement }

type internal RecallCursor =
    { filter: string
      snapshot: int64
      after: int64 }

/// A detached snapshot page. Trimming preserves its query identity and continuation.
type RecallPage internal (cursor: RecallCursor, entries: RecallEntry list, continuation: string option) =
    member _.snapshot = cursor.snapshot
    member _.entries = entries
    member _.continuation = continuation

    member this.Take(count) =
        if count < 1 then
            invalidArg "count" "A recall page must retain at least one record."

        if count >= entries.Length then
            this
        else
            let retained = List.take count entries

            let next =
                { cursor with
                    after = (List.last retained).position }

            RecallPage(cursor, retained, Some(Serialization.encode next |> Convert.ToBase64String))

[<AutoOpen>]
module RecallStore =
    type Store with
        member this.Recall
            (session, filter: RecallFilter, cursor: string option, pageSize: int, offset: int64, maximumBytes: int)
            =
            this.Transact(fun transaction ->
                if
                    pageSize < 1
                    || pageSize > 32
                    || maximumBytes < 1
                    || maximumBytes > 16_384
                    || offset < 0L
                then
                    Dispatch.reject "Recall bounds are invalid."

                if offset <> 0L && filter.identity.IsNone then
                    Dispatch.reject "A byte offset requires one record identity."

                if filter.scope <> "history" && filter.scope <> "content" then
                    Dispatch.reject "Recall scope must be history or content."

                if
                    filter.fromTime.IsSome
                    && filter.untilTime.IsSome
                    && filter.fromTime.Value > filter.untilTime.Value
                then
                    Dispatch.reject "Recall time bounds are reversed."

                let identity =
                    Serialization.encode (session, filter, offset, maximumBytes)
                    |> ContentDigest.compute
                    |> ContentDigest.toText

                let maximum =
                    scalar transaction "SELECT next_position - 1 FROM metadata WHERE id = 1;" []
                    |> unbox<int64>

                let cursor =
                    match cursor with
                    | Some value ->
                        let parsed = Serialization.decodeCursor<RecallCursor> "Recall" value

                        if
                            parsed.filter <> identity
                            || parsed.snapshot < 0L
                            || parsed.snapshot > maximum
                            || parsed.after < 0L
                            || parsed.after > parsed.snapshot
                        then
                            Dispatch.reject "Recall cursor does not match this query."

                        parsed
                    | None ->
                        { filter = identity
                          snapshot = maximum
                          after = 0L }

                let source =
                    if filter.scope = "history" then
                        """
                        SELECT 'input' AS kind, i.id, i.position, i.recorded_at, json_extract(i.metadata, '$.principal') AS principal, i.payload, i.metadata
                        FROM inputs i WHERE i.session_id = @session
                        UNION ALL
                        SELECT 'call', c.id, c.position, c.recorded_at, s.principal, c.payload, c.metadata
                        FROM calls c JOIN sessions s ON s.id = c.session_id WHERE c.session_id = @session
                        UNION ALL
                        SELECT 'attempt', a.id, a.position, a.recorded_at, s.principal, a.payload, a.metadata
                        FROM attempts a JOIN calls c ON c.id = a.call_id JOIN sessions s ON s.id = c.session_id
                        WHERE c.session_id = @session AND a.completed = 1
                        """
                    else
                        """
                        SELECT 'content' AS kind, o.digest AS id, o.position, o.recorded_at, '' AS principal,
                        CAST(json_object('digest', o.digest, 'byte_length', o.byte_length, 'media_type', o.media_type, 'available', o.available) AS BLOB) AS payload, CAST('{}' AS BLOB) AS metadata
                        FROM content_objects o JOIN content_access access ON access.digest = o.digest
                        WHERE access.session_id = @session AND access.position <= @snapshot
                        """

                // Match decoded string values, not JSON keys or escaped storage bytes.
                // Returned slices still contain the original, unmodified record encoding.
                let sql =
                    "WITH records AS ("
                    + source
                    + """), page AS (
                        SELECT * FROM records WHERE position > @after AND position <= @snapshot
                        AND (@id IS NULL OR id = @id) ORDER BY position LIMIT 129
                    )
                    SELECT kind, id, position, recorded_at, principal, COALESCE(length(payload), json_extract(metadata, '$.byteLength')), CASE WHEN kind = 'attempt' THEN COALESCE(payload, X'') ELSE substr(COALESCE(payload, X''), @offset + 1, @bytes) END,
                        (@kind IS NULL OR kind = @kind) AND (@principal IS NULL OR principal = @principal)
                        AND (@from IS NULL OR recorded_at >= @from) AND (@until IS NULL OR recorded_at <= @until)
                        AND (@query IS NULL OR (kind = 'attempt' AND payload IS NOT NULL) OR EXISTS (
                            SELECT 1 FROM json_tree(CAST(COALESCE(payload, metadata) AS TEXT)) AS text
                            WHERE text.type = 'text' AND instr(text.atom, @query) > 0
                        )), payload IS NOT NULL, metadata
                    FROM page ORDER BY position;
                    """

                let optionalNumber value =
                    value |> Option.map box |> Option.defaultValue (box DBNull.Value)

                let rows =
                    query
                        transaction
                        sql
                        [ "@session", box (SessionId.toText session)
                          "@after", box cursor.after
                          "@snapshot", box cursor.snapshot
                          "@kind", Database.optionalText filter.kind
                          "@id", Database.optionalText filter.identity
                          "@principal", Database.optionalText filter.principal
                          "@query", Database.optionalText filter.query
                          "@from", optionalNumber filter.fromTime
                          "@until", optionalNumber filter.untilTime
                          "@offset", box offset
                          "@bytes", box maximumBytes ]
                        (fun reader ->
                            reader.GetBoolean 7,
                            { kind = reader.GetString 0
                              id = reader.GetString 1
                              position = reader.GetInt64 2
                              recordedAt = reader.GetInt64 3
                              principal = reader.GetString 4
                              byteLength = reader.GetInt64 5
                              offset = offset
                              bytes =
                                if reader.IsDBNull 6 then
                                    [||]
                                else
                                    reader.GetFieldValue<byte[]> 6
                              available = reader.GetBoolean 8
                              metadata =
                                use document =
                                    JsonDocument.Parse(ReadOnlyMemory<byte>(reader.GetFieldValue<byte[]> 9))

                                document.RootElement.Clone() })

                let mutable processed = 0
                let mutable after = cursor.after
                let entries = ResizeArray<RecallEntry>()

                while processed < min 128 rows.Length && entries.Count < pageSize do
                    let matches, stored = rows[processed]

                    let matches, entry =
                        if matches && stored.kind = "attempt" && stored.available then
                            let bytes = decodeAttempt transaction stored.bytes |> Serialization.encode

                            let matches =
                                match filter.query with
                                | None -> true
                                | Some text ->
                                    scalar
                                        transaction
                                        "SELECT EXISTS(SELECT 1 FROM json_tree(@payload) WHERE type = 'text' AND instr(atom, @query) > 0);"
                                        [ "@payload", box (Utf8.decode bytes); "@query", box text ]
                                    |> unbox<int64>
                                    |> (<>) 0L

                            matches,
                            { stored with
                                byteLength = bytes.LongLength
                                bytes =
                                    if offset >= bytes.LongLength then
                                        [||]
                                    else
                                        bytes[int offset .. min (bytes.Length - 1) (int offset + maximumBytes - 1)] }
                        else
                            matches, stored

                    after <- entry.position
                    processed <- processed + 1

                    if matches then
                        if offset > entry.byteLength then
                            Dispatch.reject "Byte offset is beyond this record."

                        entries.Add entry

                let continuation =
                    if processed >= rows.Length then
                        None
                    else
                        Some(Serialization.encode { cursor with after = after } |> Convert.ToBase64String)

                RecallPage(cursor, List.ofSeq entries, continuation))
