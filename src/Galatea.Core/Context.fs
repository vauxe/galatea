namespace Galatea.Core

module Context =

    let private add left right =
        if
            left = System.Int64.MaxValue
            || right = System.Int64.MaxValue
            || left > System.Int64.MaxValue - right
        then
            System.Int64.MaxValue
        else
            left + right

    let private text value =
        try
            int64 (Utf8.byteCount value) |> add 16L
        with :? System.Text.EncoderFallbackException ->
            System.Int64.MaxValue

    let private exact value = value |> ExactText.value |> text

    let private reference value =
        [ value |> ExactContentRef.digest |> ContentDigest.toText |> text
          value |> ExactContentRef.mediaType |> text
          16L
          value |> ExactContentRef.preview |> Option.map exact |> Option.defaultValue 0L ]
        |> List.fold add 0L

    let private contentPart =
        function
        | ContentPart.Text value -> exact value
        | ContentPart.Media value
        | ContentPart.Reference value -> reference value

    let private stateContent value =
        value |> AgentContent.content |> List.map contentPart |> List.fold add 16L

    let private nonBlank value = value |> NonBlankText.text |> exact

    let private evidenceReference =
        function
        | EvidenceRef.Event id -> id |> EventId.toText |> text
        | EvidenceRef.History id -> id |> HistoryId.toText |> text
        | EvidenceRef.Content digest -> digest |> ContentDigest.toText |> text

    let private evidence value =
        value |> Evidence.references |> List.map evidenceReference |> List.fold add 16L

    let private goalStatus =
        function
        | GoalStatus.Active -> 16L
        | GoalStatus.Deferred reason
        | GoalStatus.Retired reason -> nonBlank reason |> add 16L
        | GoalStatus.Completed(reason, references) -> [ nonBlank reason; evidence references; 16L ] |> List.fold add 0L

    let private memoryKind =
        function
        | MemoryKind.Note
        | MemoryKind.DirectStatement
        | MemoryKind.Observation -> 16L
        | MemoryKind.Inference metadata ->
            [ metadata.confidence
              |> Confidence.value
              |> fun value -> value.ToString(System.Globalization.CultureInfo.InvariantCulture)
              |> text
              nonBlank metadata.uncertainty
              16L ]
            |> List.fold add 0L
        | MemoryKind.Summary metadata ->
            [ nonBlank metadata.scope; nonBlank metadata.knownOmissions; 16L ]
            |> List.fold add 0L

    let private event value =
        [ value |> AgentEvent.id |> EventId.toText |> text
          value |> AgentEvent.thread |> ThreadId.toText |> text
          value |> AgentEvent.source |> EventSource.adapter |> text
          value |> AgentEvent.source |> EventSource.channel |> text
          value |> AgentEvent.content |> List.map contentPart |> List.fold add 16L ]
        |> List.fold add 0L

    let private profile value =
        value |> Profile.content |> stateContent |> add 16L

    let private goal value =
        [ value |> Goal.id |> GoalId.toText |> text
          value |> Goal.content |> stateContent
          value |> Goal.status |> goalStatus
          16L ]
        |> List.fold add 0L

    let private memory value =
        let body = Memory.body value

        [ value |> Memory.id |> MemoryItemId.toText |> text
          body |> MemoryBody.content |> stateContent
          body |> MemoryBody.evidence |> evidence
          body |> MemoryBody.kind |> memoryKind
          16L ]
        |> List.fold add 0L

    let private history value =
        [ value |> HistoryCandidate.id |> HistoryId.toText |> text
          16L
          match HistoryCandidate.detail value with
          | HistoryDetail.Empty
          | HistoryDetail.Unavailable -> 16L
          | HistoryDetail.Available content -> stateContent content ]
        |> List.fold add 0L

    let private permission =
        function
        | DecisionPermission.Change _
        | DecisionPermission.Call Capability.Reply
        | DecisionPermission.Call Capability.Reminder
        | DecisionPermission.Continue -> 16L
        | DecisionPermission.Call(Capability.Tool contract) ->
            add
                (contract |> ToolContractKey.name |> NonBlankText.text |> exact)
                (contract |> ToolContractKey.digest |> ContentDigest.toText |> text)

    let private takeForward remaining measure values =
        let rec take used selected =
            function
            | [] -> List.rev selected, used, 0L
            | head :: tail ->
                let cost = measure head

                if cost <= remaining - used then
                    take (used + cost) (head :: selected) tail
                else
                    List.rev selected, used, int64 (List.length (head :: tail))

        take 0L [] values

    let private takeRecent remaining measure values =
        let selected, used, omitted = values |> List.rev |> takeForward remaining measure
        List.rev selected, used, omitted

    let build
        maximumUtf8Bytes
        instruction
        decisionFormat
        thread
        views
        eventValue
        permissions
        historyValues
        omittedHistory
        =
        if maximumUtf8Bytes <= 0L || omittedHistory < 0L then
            Error ContextBuildError.InvalidLimit
        elif AgentEvent.thread eventValue <> ThreadContext.id thread then
            Error ContextBuildError.EventThreadMismatch
        else
            let required =
                [ stateContent instruction
                  stateContent decisionFormat
                  profile (CurrentViews.profile views)
                  event eventValue
                  permissions
                  |> DecisionPermissions.values
                  |> List.map permission
                  |> List.fold add 16L
                  256L ]
                |> List.fold add 0L

            if required > maximumUtf8Bytes then
                Error ContextBuildError.RequiredContentTooLarge
            else
                let goals, goalCost, omittedGoals =
                    CurrentViews.goals views |> takeForward (maximumUtf8Bytes - required) goal

                let history, historyCost, omittedSelectedHistory =
                    historyValues |> takeRecent (maximumUtf8Bytes - required - goalCost) history

                let memories, _, omittedMemories =
                    CurrentViews.memories views
                    |> List.sortByDescending (fun value -> Memory.pin value = MemoryPin.Pinned)
                    |> takeForward (maximumUtf8Bytes - required - goalCost - historyCost) memory

                Ok
                    { instructionValue = instruction
                      decisionFormatValue = decisionFormat
                      threadValue = thread
                      profileValue = CurrentViews.profile views
                      goalsValue = goals
                      historyValue = history
                      memoriesValue = memories
                      omissionsValue =
                        { goals = omittedGoals
                          history = omittedHistory + omittedSelectedHistory
                          memories = omittedMemories }
                      eventValue = eventValue
                      permissionsValue = permissions }
