namespace Galatea.Runtime

open System
open System.Globalization
open Galatea.Core

[<RequireQualifiedAccess>]
type AgentRecallScope =
    | History
    | Memory
    | Content

[<RequireQualifiedAccess>]
type AgentRecallExactness =
    | Exact
    | Reference
    | Unavailable

type AgentRecallFilter =
    { scope: AgentRecallScope option
      text: string option
      source: string option
      kind: string option
      identity: string option
      fromInclusive: Instant option
      untilInclusive: Instant option }

type AgentRecallRequest =
    { filter: AgentRecallFilter
      continuation: string option
      pageSize: int }

type AgentRecallLimits =
    { maximumPageSize: int
      maximumScannedItems: int }

type AgentRecallItem =
    { scope: AgentRecallScope
      identity: string
      position: int64 option
      recordedAt: Instant option
      kind: string
      sources: string list
      exactness: AgentRecallExactness
      content: StateContent option
      contentReference: ExactContentRef option }

type AgentRecallPage =
    { items: AgentRecallItem list
      continuation: string option }

[<RequireQualifiedAccess>]
type AgentRecallFailure =
    | InvalidLimit
    | InvalidRequest
    | InvalidContinuation
    | MissingThread
    | State of AgentSessionFailure
    | Store of AgentStoreError
    | History of AgentHistoryFailure
    | Inspection of AgentInspectionFailure
    | Corrupt of string

type private RecallCursor =
    { signature: string
      historyThrough: HistoryCeiling
      stateRevision: int64
      contentThrough: int64
      scope: int
      historyAfter: int64
      memoryAfter: string option
      contentAfter: int64 }

module AgentRecall =

    let private scopeNumber =
        function
        | AgentRecallScope.History -> 0
        | AgentRecallScope.Memory -> 1
        | AgentRecallScope.Content -> 2

    let private scopeText =
        function
        | AgentRecallScope.History -> "history"
        | AgentRecallScope.Memory -> "memory"
        | AgentRecallScope.Content -> "content"

    let private instantText =
        function
        | None -> ""
        | Some(Instant value) -> value.ToString(CultureInfo.InvariantCulture)

    let private optionalText = Option.defaultValue ""

    let private signature (filter: AgentRecallFilter) =
        Canonical.fields
            [ filter.scope |> Option.map scopeText |> optionalText
              optionalText filter.text
              optionalText filter.source
              optionalText filter.kind
              optionalText filter.identity
              instantText filter.fromInclusive
              instantText filter.untilInclusive ]
        |> Utf8.encode
        |> fun bytes -> ContentDigest.compute bytes.LongLength bytes
        |> Result.map ContentDigest.toText
        |> Result.defaultWith (fun error -> invalidOp (sprintf "recall filter digest failed: %A" error))

    let private base64UrlEncode bytes =
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')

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

    let private encodeCursor (cursor: RecallCursor) =
        [ cursor.signature
          cursor.historyThrough.events.ToString(CultureInfo.InvariantCulture)
          cursor.historyThrough.operations.ToString(CultureInfo.InvariantCulture)
          cursor.historyThrough.observations.ToString(CultureInfo.InvariantCulture)
          cursor.stateRevision.ToString(CultureInfo.InvariantCulture)
          cursor.contentThrough.ToString(CultureInfo.InvariantCulture)
          cursor.scope.ToString(CultureInfo.InvariantCulture)
          cursor.historyAfter.ToString(CultureInfo.InvariantCulture)
          cursor.memoryAfter |> Option.defaultValue ""
          cursor.contentAfter.ToString(CultureInfo.InvariantCulture) ]
        |> String.concat "\n"
        |> Utf8.encode
        |> base64UrlEncode

    let private int64Value (text: string) =
        match Int64.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture) with
        | true, value -> Some value
        | false, _ -> None

    let private intValue (text: string) =
        match Int32.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture) with
        | true, value -> Some value
        | false, _ -> None

    let private decodeCursor (expectedSignature: string) (value: string) : RecallCursor option =
        if String.IsNullOrWhiteSpace value || Utf8.byteCount value > 4096 then
            None
        else
            value
            |> base64UrlDecode
            |> Option.bind (fun bytes ->
                try
                    match Utf8.decode(bytes).Split '\n' with
                    | [| cursorSignature
                         eventsThrough
                         operationsThrough
                         observationsThrough
                         stateRevision
                         contentThrough
                         scope
                         historyAfter
                         memoryAfter
                         contentAfter |] when
                        String.Equals(cursorSignature, expectedSignature, StringComparison.Ordinal)
                        ->
                        match
                            int64Value eventsThrough,
                            int64Value operationsThrough,
                            int64Value observationsThrough,
                            int64Value stateRevision,
                            int64Value contentThrough,
                            intValue scope,
                            int64Value historyAfter,
                            int64Value contentAfter
                        with
                        | Some eventCeiling,
                          Some operationCeiling,
                          Some observationCeiling,
                          Some revision,
                          Some contentCeiling,
                          Some currentScope,
                          Some historyPosition,
                          Some contentPosition when
                            eventCeiling >= 0L
                            && operationCeiling >= 0L
                            && observationCeiling >= 0L
                            && revision >= 0L
                            && contentCeiling >= 0L
                            && currentScope >= 0
                            && currentScope <= 2
                            && historyPosition >= 0L
                            && contentPosition >= 0L
                            && contentPosition <= contentCeiling
                            ->
                            Some
                                { signature = cursorSignature
                                  historyThrough =
                                    { events = eventCeiling
                                      operations = operationCeiling
                                      observations = observationCeiling }
                                  stateRevision = revision
                                  contentThrough = contentCeiling
                                  scope = currentScope
                                  historyAfter = historyPosition
                                  memoryAfter = if memoryAfter = "" then None else Some memoryAfter
                                  contentAfter = contentPosition }
                        | _ -> None
                    | _ -> None
                with
                | :? Text.DecoderFallbackException
                | :? ArgumentException -> None)

    let private included (filter: AgentRecallFilter) (scope: AgentRecallScope) =
        filter.scope |> Option.forall ((=) scope)

    let private nextScope (filter: AgentRecallFilter) (start: int) =
        [ start..2 ]
        |> List.tryFind (fun value ->
            included
                filter
                (match value with
                 | 0 -> AgentRecallScope.History
                 | 1 -> AgentRecallScope.Memory
                 | _ -> AgentRecallScope.Content))
        |> Option.defaultValue 3

    let private validOptional value =
        value
        |> Option.forall (fun text -> not (String.IsNullOrWhiteSpace text) && int64 (Utf8.byteCount text) <= 4096L)

    let private validRequest (limits: AgentRecallLimits) (request: AgentRecallRequest) =
        limits.maximumPageSize > 0
        && limits.maximumScannedItems >= limits.maximumPageSize
        && request.pageSize >= 1
        && request.pageSize <= limits.maximumPageSize
        && validOptional request.filter.text
        && validOptional request.filter.source
        && validOptional request.filter.kind
        && validOptional request.filter.identity
        && (match request.filter.fromInclusive, request.filter.untilInclusive with
            | Some(Instant first), Some(Instant last) -> first <= last
            | _ -> true)

    let private historyKind =
        function
        | HistoryCandidateKind.Event EventKind.Input -> "input"
        | HistoryCandidateKind.Event EventKind.Startup -> "startup"
        | HistoryCandidateKind.Event EventKind.Reminder -> "reminder"
        | HistoryCandidateKind.Event EventKind.OperationChange -> "operation_change"
        | HistoryCandidateKind.Event EventKind.Continuation -> "continuation"
        | HistoryCandidateKind.Reply -> "reply"
        | HistoryCandidateKind.StateChange -> "state_change"
        | HistoryCandidateKind.Operation -> "operation"
        | HistoryCandidateKind.Observation -> "observation"
        | HistoryCandidateKind.Failure -> "failure"

    let private historySources =
        function
        | HistorySource.Event source ->
            [ yield EventSource.adapter source
              yield EventSource.channel source

              match EventSource.authenticatedPrincipal source with
              | Some principal ->
                  yield AuthenticatedPrincipal.identity principal
                  yield AuthenticatedPrincipal.assurance principal
              | None -> () ]
        | HistorySource.Agent agent -> [ AgentId.toText agent ]
        | HistorySource.Operation operation -> [ OperationId.toText operation ]

    let private historyItem candidate =
        let detail = HistoryCandidate.detail candidate

        let content =
            match detail with
            | HistoryDetail.Empty
            | HistoryDetail.Unavailable -> None
            | HistoryDetail.Available value -> Some value

        { scope = AgentRecallScope.History
          identity = candidate |> HistoryCandidate.id |> HistoryId.toText
          position = Some(candidate |> HistoryCandidate.position |> HistoryPosition.toInt64)
          recordedAt = Some(HistoryCandidate.recordedAt candidate)
          kind = candidate |> HistoryCandidate.kind |> historyKind
          sources = candidate |> HistoryCandidate.source |> historySources
          exactness =
            match detail with
            | HistoryDetail.Unavailable -> AgentRecallExactness.Unavailable
            | HistoryDetail.Empty
            | HistoryDetail.Available _ -> AgentRecallExactness.Exact
          content = content
          contentReference = None }

    let private evidenceSource =
        function
        | EvidenceRef.Event id -> "event:" + EventId.toText id
        | EvidenceRef.History id -> "history:" + HistoryId.toText id
        | EvidenceRef.Content digest -> "content:" + ContentDigest.toText digest

    let private memoryKind =
        function
        | MemoryKind.Note -> "note"
        | MemoryKind.DirectStatement -> "direct_statement"
        | MemoryKind.Observation -> "observation"
        | MemoryKind.Inference _ -> "inference"
        | MemoryKind.Summary _ -> "summary"

    let private memoryItem memory =
        let body = Memory.body memory

        { scope = AgentRecallScope.Memory
          identity = memory |> Memory.id |> MemoryItemId.toText
          position = None
          recordedAt = None
          kind = body |> MemoryBody.kind |> memoryKind
          sources = body |> MemoryBody.evidence |> Evidence.references |> List.map evidenceSource
          exactness = AgentRecallExactness.Exact
          content = Some(MemoryBody.content body)
          contentReference = None }

    let private contentItem (item: AgentContentObjectItem) =
        ContentDigest.tryParse item.digest
        |> Result.mapError (fun error -> AgentRecallFailure.Corrupt(sprintf "%A" error))
        |> Result.bind (fun digest ->
            ExactContentRef.tryCreate digest item.mediaType item.byteLength None
            |> Result.mapError (fun error -> AgentRecallFailure.Corrupt(sprintf "%A" error)))
        |> Result.map (fun reference ->
            { scope = AgentRecallScope.Content
              identity = item.digest
              position = Some item.position
              recordedAt = Some(Instant item.createdAt)
              kind = item.mediaType
              sources = []
              exactness = AgentRecallExactness.Reference
              content = None
              contentReference = Some reference })

    let private partText =
        function
        | AgentContent.Text text -> ExactText.value text
        | AgentContent.Media reference
        | AgentContent.Reference reference ->
            String.concat
                " "
                [ reference |> ExactContentRef.digest |> ContentDigest.toText
                  ExactContentRef.mediaType reference
                  reference
                  |> ExactContentRef.preview
                  |> Option.map ExactText.value
                  |> Option.defaultValue "" ]

    let private searchable (item: AgentRecallItem) =
        [ yield item.identity
          yield item.kind
          yield! item.sources

          match item.content with
          | Some content -> yield! content |> StateContent.content |> List.map partText
          | None -> ()

          match item.contentReference with
          | Some reference ->
              yield reference |> ExactContentRef.digest |> ContentDigest.toText
              yield ExactContentRef.mediaType reference
          | None -> () ]
        |> String.concat "\n"

    let private matches (filter: AgentRecallFilter) (item: AgentRecallItem) =
        let equals expected actual =
            expected
            |> Option.forall (fun value -> String.Equals(value, actual, StringComparison.Ordinal))

        let sourceMatches =
            filter.source
            |> Option.forall (fun expected ->
                item.sources
                |> List.exists (fun actual -> String.Equals(expected, actual, StringComparison.Ordinal)))

        let timeMatches =
            let lower =
                match filter.fromInclusive, item.recordedAt with
                | None, _ -> true
                | Some(Instant expected), Some(Instant actual) -> actual >= expected
                | Some _, None -> false

            let upper =
                match filter.untilInclusive, item.recordedAt with
                | None, _ -> true
                | Some(Instant expected), Some(Instant actual) -> actual <= expected
                | Some _, None -> false

            lower && upper

        equals filter.identity item.identity
        && equals filter.kind item.kind
        && sourceMatches
        && timeMatches
        && (filter.text
            |> Option.forall (fun expected -> (searchable item).Contains(expected, StringComparison.OrdinalIgnoreCase)))

    let private memoryIsIncluded (filter: AgentRecallFilter) = included filter AgentRecallScope.Memory

    let search contentLimits viewLimits (limits: AgentRecallLimits) agent thread (request: AgentRecallRequest) store =
        if
            limits.maximumPageSize < 1
            || limits.maximumScannedItems < limits.maximumPageSize
        then
            Error AgentRecallFailure.InvalidLimit
        elif not (validRequest limits request) then
            Error AgentRecallFailure.InvalidRequest
        else
            let loaded =
                AgentStore.recallSnapshot store
                |> Result.mapError AgentRecallFailure.Store
                |> Result.bind (fun snapshot ->
                    AgentSession.decode viewLimits snapshot.state
                    |> Result.mapError AgentRecallFailure.State
                    |> Result.bind (fun state ->
                        AgentSession.readThread thread store
                        |> Result.mapError AgentRecallFailure.State
                        |> Result.map (fun storedThread -> snapshot, state, storedThread)))

            match loaded with
            | Error failure -> Error failure
            | Ok(_, state, _) when AgentState.agent state <> agent ->
                Error(AgentRecallFailure.Corrupt "the requested agent differs from the stored agent")
            | Ok(_, _, None) -> Error AgentRecallFailure.MissingThread
            | Ok(snapshot, state, Some _) ->
                let filterSignature = signature request.filter

                let initial: RecallCursor =
                    { signature = filterSignature
                      historyThrough = snapshot.history
                      stateRevision = snapshot.state.revision
                      contentThrough = max 0L (snapshot.state.nextPublicationPosition - 1L)
                      scope = nextScope request.filter 0
                      historyAfter = 0L
                      memoryAfter = None
                      contentAfter = 0L }

                let cursor =
                    match request.continuation with
                    | None -> Ok initial
                    | Some value ->
                        match decodeCursor filterSignature value with
                        | Some decoded when
                            (not (memoryIsIncluded request.filter)
                             || decoded.stateRevision = snapshot.state.revision)
                            && included
                                request.filter
                                (match decoded.scope with
                                 | 0 -> AgentRecallScope.History
                                 | 1 -> AgentRecallScope.Memory
                                 | _ -> AgentRecallScope.Content)
                            ->
                            Ok decoded
                        | _ -> Error AgentRecallFailure.InvalidContinuation

                cursor
                |> Result.bind (fun start ->
                    let found = ResizeArray<AgentRecallItem>()
                    let mutable current = start
                    let mutable scanned = 0
                    let mutable failure: AgentRecallFailure option = None

                    let room () =
                        found.Count < request.pageSize
                        && scanned < limits.maximumScannedItems
                        && current.scope < 3
                        && failure.IsNone

                    while room () do
                        match current.scope with
                        | 0 ->
                            let batchSize = min 64 (limits.maximumScannedItems - scanned)

                            match
                                AgentHistory.readRange
                                    contentLimits
                                    batchSize
                                    agent
                                    thread
                                    current.historyAfter
                                    current.historyThrough
                                    store
                            with
                            | Error error -> failure <- Some(AgentRecallFailure.History error)
                            | Ok page ->
                                let mutable index = 0

                                while index < page.items.Length && room () do
                                    let candidate = page.items[index]
                                    let position = candidate |> HistoryCandidate.position |> HistoryPosition.toInt64
                                    current <- { current with historyAfter = position }
                                    scanned <- scanned + 1
                                    let item = historyItem candidate

                                    if matches request.filter item then
                                        found.Add item

                                    index <- index + 1

                                if index = page.items.Length && not page.hasMore then
                                    current <-
                                        { current with
                                            scope = nextScope request.filter 1 }
                        | 1 ->
                            let remaining =
                                state
                                |> AgentState.views
                                |> CurrentViews.memories
                                |> List.sortBy (Memory.id >> MemoryItemId.toText)
                                |> List.filter (fun memory ->
                                    current.memoryAfter
                                    |> Option.forall (fun after ->
                                        StringComparer.Ordinal.Compare(MemoryItemId.toText (Memory.id memory), after) > 0))

                            let mutable index = 0

                            while index < remaining.Length && room () do
                                let memory = remaining[index]
                                let identity = memory |> Memory.id |> MemoryItemId.toText

                                current <-
                                    { current with
                                        memoryAfter = Some identity }

                                scanned <- scanned + 1
                                let item = memoryItem memory

                                if matches request.filter item then
                                    found.Add item

                                index <- index + 1

                            if index = remaining.Length then
                                current <-
                                    { current with
                                        scope = nextScope request.filter 2 }
                        | 2 ->
                            let batchSize = min 64 (limits.maximumScannedItems - scanned)

                            match
                                AgentInspection.readContentRange
                                    batchSize
                                    current.contentAfter
                                    current.contentThrough
                                    store
                            with
                            | Error error -> failure <- Some(AgentRecallFailure.Inspection error)
                            | Ok page ->
                                let mutable index = 0

                                while index < page.items.Length && room () && failure.IsNone do
                                    let retained = page.items[index]

                                    current <-
                                        { current with
                                            contentAfter = retained.position }

                                    scanned <- scanned + 1

                                    match contentItem retained with
                                    | Error error -> failure <- Some error
                                    | Ok item when matches request.filter item -> found.Add item
                                    | Ok _ -> ()

                                    index <- index + 1

                                if index = page.items.Length && not page.hasMore then
                                    current <- { current with scope = 3 }
                        | _ -> ()

                    match failure with
                    | Some error -> Error error
                    | None ->
                        Ok
                            { items = List.ofSeq found
                              continuation =
                                if current.scope < 3 then
                                    Some(encodeCursor current)
                                else
                                    None })
