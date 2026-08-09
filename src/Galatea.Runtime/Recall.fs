namespace Galatea.Runtime

open System
open System.Globalization
open System.IO
open Galatea.Core
open Microsoft.Data.Sqlite

[<RequireQualifiedAccess>]
type RecallScope =
    | History
    | Memory
    | Content

[<RequireQualifiedAccess>]
type RecallExactness =
    | Exact
    | Reference
    | Summary
    | Unavailable

[<RequireQualifiedAccess>]
type RecallLimit =
    | PageSize
    | FilterBytes
    | SourcesPerItem

[<RequireQualifiedAccess>]
type RecallLimitsError = Invalid of RecallLimit

type RecallLimits =
    private
        { maximumPageSizeValue: int
          maximumFilterUtf8BytesValue: int64
          maximumSourcesPerItemValue: int }

module RecallLimits =

    let tryCreate maximumPageSize maximumFilterUtf8Bytes maximumSourcesPerItem =
        if maximumPageSize < 1 || maximumPageSize >= Int32.MaxValue then
            Error(RecallLimitsError.Invalid RecallLimit.PageSize)
        elif maximumFilterUtf8Bytes < 1L then
            Error(RecallLimitsError.Invalid RecallLimit.FilterBytes)
        elif maximumSourcesPerItem < 1 || maximumSourcesPerItem >= Int32.MaxValue then
            Error(RecallLimitsError.Invalid RecallLimit.SourcesPerItem)
        else
            Ok
                { maximumPageSizeValue = maximumPageSize
                  maximumFilterUtf8BytesValue = maximumFilterUtf8Bytes
                  maximumSourcesPerItemValue = maximumSourcesPerItem }

    let maximumPageSize limits = limits.maximumPageSizeValue
    let maximumFilterUtf8Bytes limits = limits.maximumFilterUtf8BytesValue
    let maximumSourcesPerItem limits = limits.maximumSourcesPerItemValue

type RecallFilter =
    { scope: RecallScope option
      text: string option
      source: string option
      kind: string option
      identity: string option
      fromInclusive: Instant option
      untilInclusive: Instant option }

type RecallRequest =
    { filter: RecallFilter
      continuation: string option
      pageSize: int }

type RecallItem =
    private
        { scopeValue: RecallScope
          identityValue: string
          revisionValue: int64 option
          recordedAtValue: Instant option
          kindValue: string
          sourceValues: string list
          sourcesTruncatedValue: bool
          exactnessValue: RecallExactness
          contentIdentityValue: string option
          contentValue: StateContent option
          unavailableReasonValue: string option }

module RecallItem =
    let scope item = item.scopeValue
    let identity item = item.identityValue
    let revision item = item.revisionValue
    let recordedAt item = item.recordedAtValue
    let kind item = item.kindValue
    let sources item = item.sourceValues
    let sourcesTruncated item = item.sourcesTruncatedValue
    let exactness item = item.exactnessValue
    let contentIdentity item = item.contentIdentityValue
    let content item = item.contentValue
    let unavailableReason item = item.unavailableReasonValue

type RecallPage =
    private
        { itemValues: RecallItem list
          continuationValue: string option }

module RecallPage =
    let items page = page.itemValues
    let continuation page = page.continuationValue

[<RequireQualifiedAccess>]
type RecallFailure =
    | InvalidRequest
    | InvalidContinuation
    | CorruptStore of message: string
    | StorageFailure of message: string

type RecallError = { reason: RecallFailure }

module Recall =

    type private CursorPayload =
        { version: int
          signature: string
          afterScope: string
          afterKey: string
          historyCeiling: int64
          memoryCeiling: int64
          contentCeiling: int64 }

    type private FilterSignature =
        { scope: string
          text: string
          source: string
          kind: string
          identity: string
          fromInclusive: int64 option
          untilInclusive: int64 option }

    type private OrderedItem =
        { scopeOrder: int
          numericKey: int64
          textKey: string
          item: RecallItem }

    let private error reason = Error { reason = reason }

    let private scopeText =
        function
        | RecallScope.History -> "history"
        | RecallScope.Memory -> "memory"
        | RecallScope.Content -> "content"

    let private scopeOrder =
        function
        | RecallScope.History -> 0
        | RecallScope.Memory -> 1
        | RecallScope.Content -> 2

    let private parseScope =
        function
        | "history" -> Some RecallScope.History
        | "memory" -> Some RecallScope.Memory
        | "content" -> Some RecallScope.Content
        | _ -> None

    let private instantValue (Instant value) = value

    let private signature (filter: RecallFilter) =
        { scope = filter.scope |> Option.map scopeText |> Option.defaultValue ""
          text = filter.text |> Option.defaultValue ""
          source = filter.source |> Option.defaultValue ""
          kind = filter.kind |> Option.defaultValue ""
          identity = filter.identity |> Option.defaultValue ""
          fromInclusive = filter.fromInclusive |> Option.map instantValue
          untilInclusive = filter.untilInclusive |> Option.map instantValue }
        |> Codec.encode
        |> Codec.digest

    let private base64UrlEncode bytes =
        (Convert.ToBase64String bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')

    let private base64UrlDecode (value: string) =
        try
            let normalized = value.Replace('-', '+').Replace('_', '/')

            let padded =
                match normalized.Length % 4 with
                | 0 -> normalized
                | 2 -> normalized + "=="
                | 3 -> normalized + "="
                | _ -> raise (FormatException "invalid base64url length")

            Some(Convert.FromBase64String padded)
        with :? FormatException ->
            None

    let private cursorText cursor =
        cursor |> Codec.encode |> base64UrlEncode

    let private validCursorKey payload =
        match
            parseScope payload.afterScope,
            Int64.TryParse(payload.afterKey, NumberStyles.None, CultureInfo.InvariantCulture)
        with
        | Some scope, (true, value) ->
            let ceiling =
                match scope with
                | RecallScope.History -> payload.historyCeiling
                | RecallScope.Memory -> payload.memoryCeiling
                | RecallScope.Content -> payload.contentCeiling

            value > 0L && value <= ceiling
        | _ -> false

    let private decodeCursor expectedSignature expectedScope value =
        if String.IsNullOrWhiteSpace value || Utf8.byteCount value > 4096 then
            None
        else
            value
            |> base64UrlDecode
            |> Option.bind (fun bytes -> Codec.decode<CursorPayload> bytes |> Result.toOption)
            |> Option.filter (fun payload -> not (isNull (box payload)))
            |> Option.filter (fun payload ->
                payload.version = 1
                && String.Equals(payload.signature, expectedSignature, StringComparison.Ordinal)
                && payload.historyCeiling >= 0L
                && payload.memoryCeiling >= 0L
                && payload.contentCeiling >= 0L
                && validCursorKey payload
                && (match expectedScope with
                    | None -> true
                    | Some scope -> String.Equals(payload.afterScope, scopeText scope, StringComparison.Ordinal)))

    let private optionalParameter (value: 'value option) =
        value |> Option.map box |> Option.defaultValue (box DBNull.Value)

    let private filterBytes (filter: RecallFilter) =
        [ filter.text; filter.source; filter.kind; filter.identity ]
        |> List.choose id
        |> List.fold (fun total value -> total + int64 (Utf8.byteCount value)) 0L

    let private validFilter (limits: RecallLimits) (request: RecallRequest) =
        let filter = request.filter

        let stringsAreValid =
            [ filter.text; filter.source; filter.kind; filter.identity ]
            |> List.choose id
            |> List.forall (String.IsNullOrWhiteSpace >> not)

        request.pageSize >= 1
        && request.pageSize <= RecallLimits.maximumPageSize limits
        && stringsAreValid
        && filterBytes filter <= RecallLimits.maximumFilterUtf8Bytes limits
        && (match filter.fromInclusive, filter.untilInclusive with
            | Some fromValue, Some untilValue -> instantValue fromValue <= instantValue untilValue
            | _ -> true)

    let private ceilings (connection: SqliteConnection) (transaction: SqliteTransaction) =
        let maximum sql =
            Rows.scalarInt64 connection transaction sql []

        maximum "SELECT COALESCE(MAX(history_position), 0) FROM history;",
        maximum "SELECT COALESCE(MAX(memory_position), 0) FROM memories;",
        maximum "SELECT COALESCE(MAX(content_position), 0) FROM content_values;"

    let private contentExactness content =
        if
            content
            |> StateContent.content
            |> List.exists (function
                | AgentContent.Media _
                | AgentContent.Reference _ -> true
                | AgentContent.Text _ -> false)
        then
            RecallExactness.Reference
        else
            RecallExactness.Exact

    let private boundedSources maximum (reader: SqliteDataReader) =
        let values = ResizeArray<string>()

        while values.Count <= maximum && reader.Read() do
            values.Add(reader.GetString(0))

        values |> Seq.truncate maximum |> List.ofSeq, values.Count > maximum

    let private memorySources
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        (maximum: int)
        (memoryId: string)
        (preferred: string option)
        =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT kind || ':' || reference AS source FROM memory_evidence WHERE memory_id = @memory_id ORDER BY CASE WHEN @preferred IS NOT NULL AND instr(kind || ':' || reference, @preferred) > 0 THEN 0 ELSE 1 END, evidence_index LIMIT @limit;"

        Rows.parameter command "@memory_id" memoryId
        Rows.parameter command "@preferred" (optionalParameter preferred)
        Rows.parameter command "@limit" (maximum + 1)
        use reader = command.ExecuteReader()
        boundedSources maximum reader

    let private contentSources
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        (maximum: int)
        (contentId: string)
        (preferred: string option)
        =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT source FROM (SELECT 'profile' AS source FROM profile WHERE content_id = @content_id UNION SELECT 'goal:' || goal_id FROM goals WHERE content_id = @content_id UNION SELECT 'memory:' || memory_id FROM memories WHERE content_id = @content_id UNION SELECT 'history:' || history_id FROM history WHERE content_id = @content_id UNION SELECT 'event:' || event_id FROM events WHERE content_id = @content_id UNION SELECT 'action:' || action_id FROM actions WHERE content_id = @content_id UNION SELECT 'state_change:' || event_id || ':' || change_order FROM state_changes WHERE content_id = @content_id UNION SELECT 'reminder:' || reminder_id FROM reminders WHERE content_id = @content_id) ORDER BY CASE WHEN @preferred IS NOT NULL AND instr(source, @preferred) > 0 THEN 0 ELSE 1 END, source LIMIT @limit;"

        Rows.parameter command "@content_id" contentId
        Rows.parameter command "@preferred" (optionalParameter preferred)
        Rows.parameter command "@limit" (maximum + 1)
        use reader = command.ExecuteReader()
        let sources, truncated = boundedSources maximum reader

        if List.isEmpty sources then
            [ "store:retained-content" ], false
        else
            sources, truncated

    let private historySource
        (sourceKind: string)
        (sourceIdentity: string)
        (adapter: string)
        (channel: string)
        (principal: string)
        =
        match sourceKind with
        | "agent"
        | "action" -> sourceKind + ":" + sourceIdentity
        | "event" ->
            "event:"
            + adapter
            + ":"
            + channel
            + (if String.IsNullOrEmpty principal then
                   ""
               else
                   ":" + principal)
        | value -> invalidOp (sprintf "stored history source kind is invalid: %s" value)

    let private historyItems
        (stateLimits: StateLimits)
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        (filter: RecallFilter)
        (after: int64)
        (ceiling: int64)
        (fetchLimit: int)
        =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT h.history_position, h.history_id, h.revision, h.recorded_at, h.source_kind, COALESCE(h.source_identity, ''), COALESCE(h.source_adapter, ''), COALESCE(h.source_channel, ''), COALESCE(h.source_principal, ''), h.kind, COALESCE(h.event_kind, ''), h.detail_kind, h.content_id, h.unavailable_reason FROM history h WHERE h.history_position > @after AND h.history_position <= @ceiling AND (@identity IS NULL OR h.history_id = @identity) AND (@kind IS NULL OR h.kind = @kind OR h.event_kind = @kind) AND (@from_at IS NULL OR h.recorded_at >= @from_at) AND (@until_at IS NULL OR h.recorded_at <= @until_at) AND (@source IS NULL OR instr(h.source_kind || ':' || COALESCE(h.source_identity, h.source_adapter || ':' || h.source_channel || ':' || COALESCE(h.source_principal, '')), @source) > 0) AND (@text IS NULL OR instr(COALESCE(h.unavailable_reason, ''), @text) > 0 OR EXISTS (SELECT 1 FROM content_parts p WHERE p.content_id = h.content_id AND (instr(COALESCE(p.text_value, ''), @text) > 0 OR instr(COALESCE(p.preview, ''), @text) > 0))) ORDER BY h.history_position LIMIT @limit;"

        Rows.parameter command "@after" after
        Rows.parameter command "@ceiling" ceiling
        Rows.parameter command "@identity" (optionalParameter filter.identity)
        Rows.parameter command "@kind" (optionalParameter filter.kind)
        Rows.parameter command "@from_at" (filter.fromInclusive |> Option.map instantValue |> optionalParameter)
        Rows.parameter command "@until_at" (filter.untilInclusive |> Option.map instantValue |> optionalParameter)
        Rows.parameter command "@source" (optionalParameter filter.source)
        Rows.parameter command "@text" (optionalParameter filter.text)
        Rows.parameter command "@limit" fetchLimit
        use reader = command.ExecuteReader()
        let rows = ResizeArray<_>()

        while reader.Read() do
            rows.Add(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetInt64(2),
                reader.GetInt64(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetString(6),
                reader.GetString(7),
                reader.GetString(8),
                reader.GetString(9),
                reader.GetString(10),
                reader.GetString(11),
                (if reader.IsDBNull(12) then
                     None
                 else
                     Some(reader.GetString(12))),
                (if reader.IsDBNull(13) then
                     None
                 else
                     Some(reader.GetString(13)))
            )

        reader.Close()

        rows
        |> Seq.map
            (fun
                (position,
                 id,
                 revision,
                 recordedAt,
                 sourceKind,
                 sourceIdentity,
                 adapter,
                 channel,
                 principal,
                 kind,
                 eventKind,
                 detailKind,
                 contentId,
                 unavailable) ->
                let content =
                    contentId
                    |> Option.map (fun value ->
                        Rows.loadContent connection transaction (StateLimits.content stateLimits) value
                        |> StateContent.tryCreate (StateLimits.content stateLimits)
                        |> Result.defaultWith (fun failure ->
                            invalidOp (sprintf "stored recalled history content is invalid: %A" failure)))

                let exactness =
                    match detailKind, content, unavailable with
                    | "empty", None, None -> RecallExactness.Exact
                    | "available", Some value, None -> contentExactness value
                    | "unavailable", None, Some _ -> RecallExactness.Unavailable
                    | _ -> invalidOp "stored recalled history detail is inconsistent"

                { scopeOrder = 0
                  numericKey = position
                  textKey = ""
                  item =
                    { scopeValue = RecallScope.History
                      identityValue = id
                      revisionValue = Some revision
                      recordedAtValue = Some(Instant recordedAt)
                      kindValue =
                        if String.IsNullOrEmpty eventKind then
                            kind
                        else
                            kind + ":" + eventKind
                      sourceValues = [ historySource sourceKind sourceIdentity adapter channel principal ]
                      sourcesTruncatedValue = false
                      exactnessValue = exactness
                      contentIdentityValue = contentId
                      contentValue = content
                      unavailableReasonValue = unavailable } })
        |> List.ofSeq

    let private memoryItems
        (limits: RecallLimits)
        (stateLimits: StateLimits)
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        (filter: RecallFilter)
        (after: int64)
        (ceiling: int64)
        (fetchLimit: int)
        =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT m.memory_position, m.memory_id, m.revision, m.kind, m.content_id FROM memories m WHERE m.memory_position > @after AND m.memory_position <= @ceiling AND (@identity IS NULL OR m.memory_id = @identity) AND (@kind IS NULL OR m.kind = @kind OR @kind = 'memory') AND (@source IS NULL OR EXISTS (SELECT 1 FROM memory_evidence e WHERE e.memory_id = m.memory_id AND instr(e.kind || ':' || e.reference, @source) > 0)) AND (@text IS NULL OR EXISTS (SELECT 1 FROM content_parts p WHERE p.content_id = m.content_id AND (instr(COALESCE(p.text_value, ''), @text) > 0 OR instr(COALESCE(p.preview, ''), @text) > 0))) AND ((@from_at IS NULL AND @until_at IS NULL) OR EXISTS (SELECT 1 FROM state_changes s JOIN history h ON h.history_position = s.history_position WHERE s.target_identity = m.memory_id AND (@from_at IS NULL OR h.recorded_at >= @from_at) AND (@until_at IS NULL OR h.recorded_at <= @until_at))) ORDER BY m.memory_position LIMIT @limit;"

        Rows.parameter command "@after" after
        Rows.parameter command "@ceiling" ceiling
        Rows.parameter command "@identity" (optionalParameter filter.identity)
        Rows.parameter command "@kind" (optionalParameter filter.kind)
        Rows.parameter command "@source" (optionalParameter filter.source)
        Rows.parameter command "@text" (optionalParameter filter.text)
        Rows.parameter command "@from_at" (filter.fromInclusive |> Option.map instantValue |> optionalParameter)
        Rows.parameter command "@until_at" (filter.untilInclusive |> Option.map instantValue |> optionalParameter)
        Rows.parameter command "@limit" fetchLimit
        use reader = command.ExecuteReader()
        let rows = ResizeArray<_>()

        while reader.Read() do
            rows.Add(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetInt64(2),
                reader.GetString(3),
                reader.GetString(4)
            )

        reader.Close()

        rows
        |> Seq.map (fun (position, id, revision, kind, contentId) ->
            let content =
                Rows.loadContent connection transaction (StateLimits.content stateLimits) contentId
                |> StateContent.tryCreate (StateLimits.content stateLimits)
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "stored recalled memory content is invalid: %A" failure))

            let sources, truncated =
                memorySources connection transaction (RecallLimits.maximumSourcesPerItem limits) id filter.source

            { scopeOrder = 1
              numericKey = position
              textKey = id
              item =
                { scopeValue = RecallScope.Memory
                  identityValue = id
                  revisionValue = Some revision
                  recordedAtValue = None
                  kindValue = "memory:" + kind
                  sourceValues = sources
                  sourcesTruncatedValue = truncated
                  exactnessValue =
                    if String.Equals(kind, "summary", StringComparison.Ordinal) then
                        RecallExactness.Summary
                    else
                        contentExactness content
                  contentIdentityValue = Some contentId
                  contentValue = Some content
                  unavailableReasonValue = None } })
        |> List.ofSeq

    let private contentItems
        (limits: RecallLimits)
        (stateLimits: StateLimits)
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        (filter: RecallFilter)
        (after: int64)
        (ceiling: int64)
        (fetchLimit: int)
        =
        if
            filter.kind
            |> Option.exists (fun value -> not (String.Equals(value, "content", StringComparison.Ordinal)))
        then
            []
        else
            use command = connection.CreateCommand()
            command.Transaction <- transaction

            command.CommandText <-
                "SELECT c.content_position, c.content_id FROM content_values c WHERE c.content_position > @after AND c.content_position <= @ceiling AND (@identity IS NULL OR c.content_id = @identity) AND (@text IS NULL OR EXISTS (SELECT 1 FROM content_parts p WHERE p.content_id = c.content_id AND (instr(COALESCE(p.text_value, ''), @text) > 0 OR instr(COALESCE(p.preview, ''), @text) > 0))) AND (@source IS NULL OR EXISTS (SELECT 1 FROM (SELECT 'profile' AS source FROM profile WHERE content_id = c.content_id UNION SELECT 'goal:' || goal_id FROM goals WHERE content_id = c.content_id UNION SELECT 'memory:' || memory_id FROM memories WHERE content_id = c.content_id UNION SELECT 'history:' || history_id FROM history WHERE content_id = c.content_id UNION SELECT 'event:' || event_id FROM events WHERE content_id = c.content_id UNION SELECT 'action:' || action_id FROM actions WHERE content_id = c.content_id UNION SELECT 'state_change:' || event_id || ':' || change_order FROM state_changes WHERE content_id = c.content_id UNION SELECT 'reminder:' || reminder_id FROM reminders WHERE content_id = c.content_id) referenced WHERE instr(referenced.source, @source) > 0)) AND ((@from_at IS NULL AND @until_at IS NULL) OR EXISTS (SELECT 1 FROM (SELECT recorded_at AS observed_at FROM history WHERE content_id = c.content_id UNION SELECT admitted_at FROM events WHERE content_id = c.content_id UNION SELECT recorded_at FROM action_changes WHERE content_id = c.content_id OR running_handle_content_id = c.content_id UNION SELECT created_at FROM reminders WHERE content_id = c.content_id) timed WHERE (@from_at IS NULL OR timed.observed_at >= @from_at) AND (@until_at IS NULL OR timed.observed_at <= @until_at))) ORDER BY c.content_position LIMIT @limit;"

            Rows.parameter command "@after" after
            Rows.parameter command "@ceiling" ceiling
            Rows.parameter command "@identity" (optionalParameter filter.identity)
            Rows.parameter command "@text" (optionalParameter filter.text)
            Rows.parameter command "@source" (optionalParameter filter.source)

            Rows.parameter command "@from_at" (filter.fromInclusive |> Option.map instantValue |> optionalParameter)

            Rows.parameter command "@until_at" (filter.untilInclusive |> Option.map instantValue |> optionalParameter)

            Rows.parameter command "@limit" fetchLimit
            use reader = command.ExecuteReader()
            let identities = ResizeArray<int64 * string>()

            while reader.Read() do
                identities.Add(reader.GetInt64(0), reader.GetString(1))

            reader.Close()

            identities
            |> Seq.map (fun (position, id) ->
                let sources, truncated =
                    contentSources connection transaction (RecallLimits.maximumSourcesPerItem limits) id filter.source

                let content =
                    Rows.loadContent connection transaction (StateLimits.content stateLimits) id
                    |> StateContent.tryCreate (StateLimits.content stateLimits)
                    |> Result.defaultWith (fun failure ->
                        invalidOp (sprintf "stored recalled content is invalid: %A" failure))

                { scopeOrder = 2
                  numericKey = position
                  textKey = id
                  item =
                    { scopeValue = RecallScope.Content
                      identityValue = id
                      revisionValue = None
                      recordedAtValue = None
                      kindValue = "content"
                      sourceValues = sources
                      sourcesTruncatedValue = truncated
                      exactnessValue = contentExactness content
                      contentIdentityValue = Some id
                      contentValue = Some content
                      unavailableReasonValue = None } })
            |> List.ofSeq

    let private afterValues cursor =
        match
            cursor
            |> Option.bind (fun value -> parseScope value.afterScope |> Option.map (fun scope -> scope, value.afterKey))
        with
        | None -> 0L, 0L, 0L, -1
        | Some(RecallScope.History, key) -> Int64.Parse(key, CultureInfo.InvariantCulture), 0L, 0L, 0
        | Some(RecallScope.Memory, key) -> 0L, Int64.Parse(key, CultureInfo.InvariantCulture), 0L, 1
        | Some(RecallScope.Content, key) -> 0L, 0L, Int64.Parse(key, CultureInfo.InvariantCulture), 2

    let search (limits: RecallLimits) (stateLimits: StateLimits) (agent: Agent) (request: RecallRequest) =
        if not (validFilter limits request) then
            error RecallFailure.InvalidRequest
        else
            try
                use connection = Store.openConnection SqliteOpenMode.ReadOnly (Agent.store agent)

                use transaction = connection.BeginTransaction(true)
                let filterSignature = signature request.filter

                let decoded =
                    match request.continuation with
                    | None -> Ok None
                    | Some value ->
                        match decodeCursor filterSignature request.filter.scope value with
                        | Some cursor -> Ok(Some cursor)
                        | None -> error RecallFailure.InvalidContinuation

                match decoded with
                | Error failure -> Error failure
                | Ok cursor ->
                    let historyCeiling, memoryCeiling, contentCeiling =
                        match cursor with
                        | Some value -> value.historyCeiling, value.memoryCeiling, value.contentCeiling
                        | None -> ceilings connection transaction

                    let historyAfter, memoryAfter, contentAfter, completedScope = afterValues cursor

                    let fetchLimit = request.pageSize + 1

                    let includes scope =
                        request.filter.scope |> Option.forall ((=) scope)

                    let history =
                        if completedScope <= 0 && includes RecallScope.History then
                            historyItems
                                stateLimits
                                connection
                                transaction
                                request.filter
                                historyAfter
                                historyCeiling
                                fetchLimit
                        else
                            []

                    let memories =
                        if completedScope <= 1 && includes RecallScope.Memory then
                            memoryItems
                                limits
                                stateLimits
                                connection
                                transaction
                                request.filter
                                memoryAfter
                                memoryCeiling
                                fetchLimit
                        else
                            []

                    let contents =
                        if completedScope <= 2 && includes RecallScope.Content then
                            contentItems
                                limits
                                stateLimits
                                connection
                                transaction
                                request.filter
                                contentAfter
                                contentCeiling
                                fetchLimit
                        else
                            []

                    let ordered =
                        history @ memories @ contents
                        |> List.sortBy (fun value -> value.scopeOrder, value.numericKey, value.textKey)

                    let page = ordered |> List.truncate request.pageSize
                    let hasMore = List.length ordered > request.pageSize

                    let continuation =
                        if not hasMore then
                            None
                        else
                            page
                            |> List.last
                            |> fun last ->
                                { version = 1
                                  signature = filterSignature
                                  afterScope = last.item.scopeValue |> scopeText
                                  afterKey = last.numericKey.ToString(CultureInfo.InvariantCulture)
                                  historyCeiling = historyCeiling
                                  memoryCeiling = memoryCeiling
                                  contentCeiling = contentCeiling }
                            |> cursorText
                            |> Some

                    transaction.Commit()

                    Ok
                        { itemValues = page |> List.map _.item
                          continuationValue = continuation }
            with
            | :? InvalidOperationException as failure -> error (RecallFailure.CorruptStore failure.Message)
            | :? SqliteException as failure -> error (RecallFailure.StorageFailure failure.Message)
            | :? IOException as failure -> error (RecallFailure.StorageFailure failure.Message)
            | :? UnauthorizedAccessException as failure -> error (RecallFailure.StorageFailure failure.Message)
