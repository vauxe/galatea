namespace Galatea.Core

open System

module private ContextMeasure =
    let overflow = Int64.MaxValue
    let private nodeOverhead = 16L

    let add left right =
        if left = overflow || right = overflow || left > overflow - right then
            overflow
        else
            left + right

    let multiply factor value =
        if value = overflow || value > (overflow - nodeOverhead) / factor then
            overflow
        else
            nodeOverhead + value * factor

    let sum values = List.fold add 0L values

    let node values = add nodeOverhead (sum values)
    let number = nodeOverhead + 20L

    let string (value: string) =
        add nodeOverhead (int64 (Utf8.byteCount value))

    let exact text =
        add nodeOverhead (ExactText.utf8ByteLength text)

    let nonBlank value = value |> NonBlankText.text |> exact

    let contentReference reference =
        node
            [ reference |> ExactContentRef.digest |> ContentDigest.toText |> string
              reference |> ExactContentRef.mediaType |> string
              number
              reference
              |> ExactContentRef.preview
              |> Option.map exact
              |> Option.defaultValue nodeOverhead ]

    let agentContent =
        function
        | AgentContent.Text text -> node [ exact text ]
        | AgentContent.Reference reference -> node [ contentReference reference ]
        | AgentContent.Media reference ->
            node
                [ contentReference reference
                  reference |> ExactContentRef.byteLength |> multiply 4L ]

    let stateContent content =
        content |> StateContent.content |> List.map agentContent |> node

    let evidenceReference =
        function
        | EvidenceRef.Event id -> id |> EventId.toText |> string
        | EvidenceRef.History id -> id |> HistoryId.toText |> string
        | EvidenceRef.Content digest -> digest |> ContentDigest.toText |> string

    let evidence value =
        value |> Evidence.references |> List.map evidenceReference |> node

    let goalStatus =
        function
        | GoalStatus.Active -> node []
        | GoalStatus.Deferred reason
        | GoalStatus.Retired reason -> node [ nonBlank reason ]
        | GoalStatus.Completed(reason, proof) -> node [ nonBlank reason; evidence proof ]

    let profile value =
        node [ number; value |> Profile.content |> stateContent ]

    let goalHeader goal =
        node
            [ goal |> GoalHeader.id |> GoalId.toText |> string
              number
              goal |> GoalHeader.status |> goalStatus ]

    let memoryKind =
        function
        | MemoryKind.Note
        | MemoryKind.DirectStatement
        | MemoryKind.Observation -> node []
        | MemoryKind.Inference metadata -> node [ number; nonBlank metadata.uncertainty ]
        | MemoryKind.Summary metadata -> node [ nonBlank metadata.scope; nonBlank metadata.knownOmissions ]

    let memory value =
        let body = Memory.body value

        node
            [ value |> Memory.id |> MemoryItemId.toText |> string
              number
              body |> MemoryBody.content |> stateContent
              body |> MemoryBody.evidence |> evidence
              body |> MemoryBody.kind |> memoryKind
              node [] ]

    let source value =
        let principal =
            value
            |> EventSource.authenticatedPrincipal
            |> Option.map (fun principal ->
                node
                    [ principal |> AuthenticatedPrincipal.identity |> string
                      principal |> AuthenticatedPrincipal.assurance |> string ])
            |> Option.defaultValue nodeOverhead

        node
            [ value |> EventSource.adapter |> string
              value |> EventSource.channel |> string
              principal ]

    let historySource =
        function
        | HistorySource.Event eventSource -> source eventSource
        | HistorySource.Agent id -> id |> AgentId.toText |> string
        | HistorySource.Action id -> id |> ActionId.toText |> string

    let historyDetail =
        function
        | HistoryDetail.Empty -> node []
        | HistoryDetail.Available content -> node [ stateContent content ]
        | HistoryDetail.Unavailable reason -> node [ nonBlank reason ]

    let history value =
        node
            [ value |> HistoryCandidate.id |> HistoryId.toText |> string
              value |> HistoryCandidate.thread |> ThreadId.toText |> string
              number
              number
              number
              value |> HistoryCandidate.source |> historySource
              node []
              value |> HistoryCandidate.detail |> historyDetail ]

    let candidate =
        function
        | ContextCandidate.Goal goal ->
            node
                [ goal |> Goal.id |> GoalId.toText |> string
                  number
                  goal |> Goal.status |> goalStatus
                  goal |> Goal.content |> stateContent ]
        | ContextCandidate.History value -> history value
        | ContextCandidate.Memory value -> memory value

    let candidateReference =
        function
        | CandidateRef.Goal id -> id |> GoalId.toText |> string
        | CandidateRef.History id -> id |> HistoryId.toText |> string
        | CandidateRef.Memory id -> id |> MemoryItemId.toText |> string

    let continuation =
        function
        | ContextContinuation.At reference -> node [ candidateReference reference ]
        | ContextContinuation.Unavailable reason -> node [ nonBlank reason ]

    let omission value =
        let range = ContextOmission.range value

        node
            [ node []
              range |> ContextRange.first |> candidateReference
              range |> ContextRange.last |> candidateReference
              number
              value |> ContextOmission.continuation |> continuation ]

    let actionCapability =
        function
        | ActionCapability.Reply
        | ActionCapability.InternalContinuation -> node []
        | ActionCapability.Tool contract ->
            node
                [ contract |> ToolContractKey.name |> nonBlank
                  contract |> ToolContractKey.digest |> ContentDigest.toText |> string ]

    let capabilities value =
        node
            [ number
              value
              |> ContextCapabilities.values
              |> ActionCapabilities.values
              |> List.map actionCapability
              |> node ]

    let requiredReference =
        function
        | RequiredContextRef.OpenOperation id -> node [ id |> ActionId.toText |> string ]
        | RequiredContextRef.Capability name
        | RequiredContextRef.Limit name -> node [ name |> ProposalItemName.value |> string ]

    let requiredItem value =
        node
            [ value |> RequiredContextItem.reference |> requiredReference
              number
              value |> RequiredContextItem.content |> stateContent ]

    let selectionMode =
        function
        | ContextSelectionMode.OrderedPrefixes -> node []

    let policy value =
        node
            [ value |> SelectionPolicy.mode |> selectionMode
              value |> SelectionPolicy.name |> nonBlank
              value |> SelectionPolicy.kinds |> List.map (fun _ -> node []) |> node ]

    let measurementPolicy =
        function
        | ContextMeasurementPolicy.LogicalUtf8V1 -> node []

    let thread value =
        node
            [ value |> ThreadContext.id |> ThreadId.toText |> string
              number
              number
              value |> ThreadContext.workingDirectory |> nonBlank ]

    let event value =
        node
            [ value |> AgentEvent.id |> EventId.toText |> string
              value |> AgentEvent.thread |> ThreadId.toText |> string
              value |> AgentEvent.source |> source
              node []
              value |> AgentEvent.content |> List.map agentContent |> node ]

    let baseRequired request =
        let views = ContextRequest.views request
        let goals = views |> CurrentViews.goals |> List.map GoalHeader.ofGoal

        node
            [ ContextMeasurementPolicy.LogicalUtf8V1 |> measurementPolicy
              request |> ContextRequest.decision |> stateContent
              request |> ContextRequest.proposalFormat |> stateContent
              request |> ContextRequest.thread |> thread
              views |> CurrentViews.profile |> profile
              goals |> List.map goalHeader |> node
              request |> ContextRequest.capabilities |> capabilities
              request |> ContextRequest.requiredItems |> List.map requiredItem |> node
              request |> ContextRequest.policy |> policy
              request |> ContextRequest.event |> event ]

type private GroupPlan =
    { candidates: ContextCandidate array
      prefixCosts: int64 array
      omissionValues: ContextOmission option array
      omissionCosts: int64 array
      representationCosts: int64 array
      minimumIndex: int
      minimumCost: int64 }

module Context =
    let measurementPolicy = ContextMeasurementPolicy.LogicalUtf8V1

    let private omissionAt page (candidates: ContextCandidate array) selectedCount =
        let materializedCount = candidates.Length

        if selectedCount < materializedCount then
            let first = candidates.[selectedCount] |> ContextCandidate.reference

            let last, remainderCount =
                match CandidatePage.remainder page with
                | Some remainder -> CandidateRemainder.last remainder, CandidateRemainder.count remainder
                | None -> candidates.[materializedCount - 1] |> ContextCandidate.reference, 0L

            Some
                { kindValue = CandidatePage.kind page
                  rangeValue = { firstValue = first; lastValue = last }
                  countValue = int64 (materializedCount - selectedCount) + remainderCount
                  continuationValue = ContextContinuation.At first }
        else
            CandidatePage.remainder page
            |> Option.map (fun remainder ->
                { kindValue = CandidatePage.kind page
                  rangeValue =
                    { firstValue = CandidateRemainder.first remainder
                      lastValue = CandidateRemainder.last remainder }
                  countValue = CandidateRemainder.count remainder
                  continuationValue = CandidateRemainder.continuation remainder })

    let private buildPlan page =
        let candidates = page |> CandidatePage.candidates |> List.toArray
        let prefixCosts = Array.zeroCreate (candidates.Length + 1)

        for index in 0 .. candidates.Length - 1 do
            prefixCosts.[index + 1] <-
                ContextMeasure.add prefixCosts.[index] (ContextMeasure.candidate candidates.[index])

        let omissionValues = Array.init (candidates.Length + 1) (omissionAt page candidates)

        let omissionCosts =
            omissionValues
            |> Array.map (Option.map ContextMeasure.omission >> Option.defaultValue 0L)

        let representationCosts =
            Array.init (candidates.Length + 1) (fun index ->
                ContextMeasure.add prefixCosts.[index] omissionCosts.[index])

        let mutable minimumIndex = 0
        let mutable minimumCost = representationCosts.[0]

        for index in 1 .. representationCosts.Length - 1 do
            if representationCosts.[index] <= minimumCost then
                minimumIndex <- index
                minimumCost <- representationCosts.[index]

        { candidates = candidates
          prefixCosts = prefixCosts
          omissionValues = omissionValues
          omissionCosts = omissionCosts
          representationCosts = representationCosts
          minimumIndex = minimumIndex
          minimumCost = minimumCost }

    let private prepare (request: ContextRequest) =
        let baseRequired = ContextMeasure.baseRequired request
        let plans = ContextRequest.pages request |> List.map buildPlan

        let minimum =
            plans |> List.map _.minimumCost |> List.fold ContextMeasure.add baseRequired

        if baseRequired = ContextMeasure.overflow || minimum = ContextMeasure.overflow then
            Error ContextBuildError.MeasurementOverflow
        else
            Ok(baseRequired, plans, minimum)

    let minimumRequiredUnits (request: ContextRequest) =
        prepare request
        |> Result.map (fun (_, _, minimum) -> ContextUnits.ofNonNegative minimum)

    let private chooseSelections (maximum: int64) (minimum: int64) (plans: GroupPlan list) =
        let rec chooseIndex (total: int64) (plan: GroupPlan) (index: int) =
            if index <= plan.minimumIndex then
                plan.minimumIndex, total
            else
                let candidateTotal =
                    ContextMeasure.add (total - plan.minimumCost) plan.representationCosts.[index]

                if candidateTotal <= maximum then
                    index, candidateTotal
                else
                    chooseIndex total plan (index - 1)

        let rec choose (total: int64) (selected: (GroupPlan * int) list) =
            function
            | [] -> List.rev selected, total
            | plan :: tail ->
                let index, nextTotal = chooseIndex total plan (plan.candidates.Length)
                choose nextTotal ((plan, index) :: selected) tail

        choose minimum [] plans

    let private buildReadSet (maximumReadValues: int) (request: ContextRequest) =
        let views = ContextRequest.views request

        let initial =
            views
            |> CurrentViews.goals
            |> List.fold
                (fun reads goal -> Map.add (CurrentStateRef.Goal(Goal.id goal)) (Goal.revision goal) reads)
                (Map.ofList [ CurrentStateRef.Profile, views |> CurrentViews.profile |> Profile.revision ])

        let addCandidate reads =
            function
            | ContextCandidate.Goal goal -> Map.add (CurrentStateRef.Goal(Goal.id goal)) (Goal.revision goal) reads
            | ContextCandidate.Memory memory ->
                Map.add (CurrentStateRef.Memory(Memory.id memory)) (Memory.revision memory) reads
            | ContextCandidate.History history ->
                Map.add (CurrentStateRef.History(HistoryCandidate.id history)) (HistoryCandidate.revision history) reads

        let stateReadValues =
            request
            |> ContextRequest.pages
            |> List.collect CandidatePage.candidates
            |> List.fold addCandidate initial
            |> Map.toList

        let thread = ContextRequest.thread request
        let capabilities = ContextRequest.capabilities request

        let currentReads =
            (stateReadValues
             |> List.map (fun (target, revision) -> ContextRead.create (ContextCurrentRef.State target) revision))
            @ [ ContextRead.create (ContextCurrentRef.Thread(ThreadContext.id thread)) (ThreadContext.revision thread)
                ContextRead.create
                    (ContextCurrentRef.Capabilities(ThreadContext.id thread))
                    (ContextCapabilities.revision capabilities) ]
            @ (request
               |> ContextRequest.requiredItems
               |> List.map (fun item ->
                   ContextRead.create
                       (ContextCurrentRef.Required(RequiredContextItem.reference item))
                       (RequiredContextItem.revision item)))

        ContextReadSet.tryCreate maximumReadValues currentReads
        |> Result.mapError ContextBuildError.InvalidCurrentReadSet

    let build (capacity: ContextCapacity) (request: ContextRequest) =
        let requiredReserve: int64 =
            ContextMeasure.add capacity.responseReserveValue capacity.recoveryReserveValue

        if
            requiredReserve = ContextMeasure.overflow
            || requiredReserve > capacity.availableRecordUnitsValue
        then
            Error(
                ContextBuildError.RecordReserveUnavailable(
                    ContextUnits.ofNonNegative requiredReserve,
                    ContextUnits.ofNonNegative capacity.availableRecordUnitsValue
                )
            )
        else
            match prepare request with
            | Error error -> Error error
            | Ok(baseRequired, plans, minimum) when minimum > capacity.maximumContextUnitsValue ->
                Error(
                    ContextBuildError.MinimumContextTooLarge(
                        ContextUnits.ofNonNegative minimum,
                        ContextUnits.ofNonNegative capacity.maximumContextUnitsValue
                    )
                )
            | Ok(baseRequired, plans, minimum) ->
                match buildReadSet capacity.maxReadValuesValue request with
                | Error error -> Error error
                | Ok currentReadSet ->
                    let selections, _ = chooseSelections capacity.maximumContextUnitsValue minimum plans

                    let selectedCandidates =
                        selections
                        |> List.collect (fun (plan, count) -> plan.candidates |> Array.take count |> Array.toList)

                    let omissions =
                        selections |> List.choose (fun (plan, count) -> plan.omissionValues.[count])

                    let selectedUnits =
                        selections
                        |> List.map (fun (plan, count) -> plan.prefixCosts.[count])
                        |> List.fold ContextMeasure.add 0L

                    let omissionUnits =
                        selections
                        |> List.map (fun (plan, count) -> plan.omissionCosts.[count])
                        |> List.fold ContextMeasure.add 0L

                    let total =
                        ContextMeasure.add baseRequired (ContextMeasure.add selectedUnits omissionUnits)

                    if total = ContextMeasure.overflow || total > capacity.maximumContextUnitsValue then
                        Error ContextBuildError.MeasurementOverflow
                    else
                        let views = ContextRequest.views request

                        Ok
                            { measurementPolicyValue = measurementPolicy
                              decisionValue = ContextRequest.decision request
                              proposalFormatValue = ContextRequest.proposalFormat request
                              threadValue = ContextRequest.thread request
                              profileValue = CurrentViews.profile views
                              goalsValue = CurrentViews.goals views |> List.map GoalHeader.ofGoal
                              capabilitiesValue = ContextRequest.capabilities request
                              requiredItemsValue = ContextRequest.requiredItems request
                              policyValue = ContextRequest.policy request
                              selectedCandidatesValue = selectedCandidates
                              omissionsValue = omissions
                              eventValue = ContextRequest.event request
                              currentReadSetValue = currentReadSet
                              accountingValue =
                                { baseRequiredUnitsValue = ContextUnits.ofNonNegative baseRequired
                                  minimumContextUnitsValue = ContextUnits.ofNonNegative minimum
                                  selectedCandidateUnitsValue = ContextUnits.ofNonNegative selectedUnits
                                  omissionUnitsValue = ContextUnits.ofNonNegative omissionUnits
                                  totalContextUnitsValue = ContextUnits.ofNonNegative total
                                  responseReserveValue = ContextUnits.ofNonNegative capacity.responseReserveValue
                                  recoveryReserveValue = ContextUnits.ofNonNegative capacity.recoveryReserveValue } }
