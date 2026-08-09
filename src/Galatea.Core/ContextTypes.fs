namespace Galatea.Core

[<RequireQualifiedAccess>]
type EventPositionError = | Negative

[<Struct>]
type EventPosition = private EventPosition of int64

module EventPosition =
    let tryCreate value =
        if value < 0L then
            Error EventPositionError.Negative
        else
            Ok(EventPosition value)

    let toInt64 (EventPosition value) = value

[<RequireQualifiedAccess>]
type HistoryPositionError = | Negative

[<Struct>]
type HistoryPosition = private HistoryPosition of int64

module HistoryPosition =
    let tryCreate value =
        if value < 0L then
            Error HistoryPositionError.Negative
        else
            Ok(HistoryPosition value)

    let toInt64 (HistoryPosition value) = value

type ThreadContext =
    private
        { idValue: ThreadId
          revisionValue: Revision
          positionValue: EventPosition
          workingDirectoryValue: NonBlankText }

module ThreadContext =
    let create id revision position workingDirectory =
        { idValue = id
          revisionValue = revision
          positionValue = position
          workingDirectoryValue = workingDirectory }

    let id thread = thread.idValue
    let revision thread = thread.revisionValue
    let position thread = thread.positionValue
    let workingDirectory thread = thread.workingDirectoryValue

[<RequireQualifiedAccess>]
type HistorySource =
    | Event of EventSource
    | Agent of AgentId
    | Action of ActionId

[<RequireQualifiedAccess>]
type HistoryCandidateKind =
    | Event of EventKind
    | Reply
    | StateChange
    | ActionIntent
    | ActionResult
    | Failure

[<RequireQualifiedAccess>]
type HistoryDetail =
    | Empty
    | Available of StateContent
    | Unavailable of reason: NonBlankText

type HistoryCandidate =
    private
        { idValue: HistoryId
          threadValue: ThreadId
          positionValue: HistoryPosition
          revisionValue: Revision
          recordedAtValue: Instant
          sourceValue: HistorySource
          kindValue: HistoryCandidateKind
          detailValue: HistoryDetail }

module HistoryCandidate =
    let create id thread position revision recordedAt source kind detail =
        { idValue = id
          threadValue = thread
          positionValue = position
          revisionValue = revision
          recordedAtValue = recordedAt
          sourceValue = source
          kindValue = kind
          detailValue = detail }

    let id history = history.idValue
    let thread history = history.threadValue
    let position history = history.positionValue
    let revision history = history.revisionValue
    let recordedAt history = history.recordedAtValue
    let source history = history.sourceValue
    let kind history = history.kindValue
    let detail history = history.detailValue

[<RequireQualifiedAccess>]
type CandidateKind =
    | Goal
    | History
    | Memory

[<RequireQualifiedAccess>]
type CandidateRef =
    | Goal of GoalId
    | History of HistoryId
    | Memory of MemoryItemId

module CandidateRef =
    let kind =
        function
        | CandidateRef.Goal _ -> CandidateKind.Goal
        | CandidateRef.History _ -> CandidateKind.History
        | CandidateRef.Memory _ -> CandidateKind.Memory

[<RequireQualifiedAccess>]
type ContextCandidate =
    | Goal of Goal
    | History of HistoryCandidate
    | Memory of Memory

module ContextCandidate =
    let reference =
        function
        | ContextCandidate.Goal goal -> CandidateRef.Goal(Goal.id goal)
        | ContextCandidate.History history -> CandidateRef.History(HistoryCandidate.id history)
        | ContextCandidate.Memory memory -> CandidateRef.Memory(Memory.id memory)

    let kind candidate =
        candidate |> reference |> CandidateRef.kind

[<RequireQualifiedAccess>]
type ContextContinuation =
    | At of CandidateRef
    | Unavailable of NonBlankText

[<RequireQualifiedAccess>]
type CandidateRemainderError =
    | InvalidCount
    | MixedKinds
    | RangeCountMismatch
    | ContinuationMismatch

type CandidateRemainder =
    internal
        { countValue: int64
          firstValue: CandidateRef
          lastValue: CandidateRef
          continuationValue: ContextContinuation }

module CandidateRemainder =
    let tryCreate count first last continuation =
        if count < 1L then
            Error CandidateRemainderError.InvalidCount
        elif CandidateRef.kind first <> CandidateRef.kind last then
            Error CandidateRemainderError.MixedKinds
        elif (count = 1L) <> (first = last) then
            Error CandidateRemainderError.RangeCountMismatch
        else
            match continuation with
            | ContextContinuation.At reference when reference <> first ->
                Error CandidateRemainderError.ContinuationMismatch
            | ContextContinuation.At _
            | ContextContinuation.Unavailable _ ->
                Ok
                    { countValue = count
                      firstValue = first
                      lastValue = last
                      continuationValue = continuation }

    let count remainder = remainder.countValue
    let first remainder = remainder.firstValue
    let last remainder = remainder.lastValue
    let continuation remainder = remainder.continuationValue

type ContextRange =
    internal
        { firstValue: CandidateRef
          lastValue: CandidateRef }

module ContextRange =
    let first range = range.firstValue
    let last range = range.lastValue

type ContextOmission =
    internal
        { kindValue: CandidateKind
          rangeValue: ContextRange
          countValue: int64
          continuationValue: ContextContinuation }

module ContextOmission =
    let kind omission = omission.kindValue
    let range omission = omission.rangeValue
    let count omission = omission.countValue
    let continuation omission = omission.continuationValue

[<RequireQualifiedAccess>]
type CandidatePageError =
    | InvalidLimit
    | LimitExceeded
    | KindMismatch of CandidateRef
    | Duplicate of CandidateRef
    | HistoryOutOfOrder of previous: HistoryPosition * current: HistoryPosition
    | RemainderKindMismatch
    | OverlappingRemainder of CandidateRef
    | CountOverflow

type CandidatePage =
    internal
        { kindValue: CandidateKind
          candidatesValue: ContextCandidate list
          candidateCountValue: int64
          remainderValue: CandidateRemainder option }

module CandidatePage =
    let private validateHistoryOrder candidates =
        let rec validate previous =
            function
            | [] -> Ok()
            | ContextCandidate.History history :: tail ->
                let current = HistoryCandidate.position history

                match previous with
                | Some value when HistoryPosition.toInt64 current <= HistoryPosition.toInt64 value ->
                    Error(CandidatePageError.HistoryOutOfOrder(value, current))
                | Some _
                | None -> validate (Some current) tail
            | ContextCandidate.Goal _ :: _
            | ContextCandidate.Memory _ :: _ -> Ok()

        validate None candidates

    let tryCreate maximumCandidates kind candidates remainder =
        if maximumCandidates < 0 then
            Error CandidatePageError.InvalidLimit
        else
            let rec validate remaining count seen =
                function
                | [] -> Ok(count, seen)
                | _ when remaining = 0 -> Error CandidatePageError.LimitExceeded
                | head :: _ when ContextCandidate.kind head <> kind ->
                    Error(CandidatePageError.KindMismatch(ContextCandidate.reference head))
                | head :: _ when Set.contains (ContextCandidate.reference head) seen ->
                    Error(CandidatePageError.Duplicate(ContextCandidate.reference head))
                | head :: tail ->
                    validate (remaining - 1) (count + 1L) (Set.add (ContextCandidate.reference head) seen) tail

            match validate maximumCandidates 0L Set.empty candidates with
            | Error error -> Error error
            | Ok(candidateCount, seen) ->
                match validateHistoryOrder candidates with
                | Error error -> Error error
                | Ok() ->
                    match remainder with
                    | Some value when CandidateRef.kind (CandidateRemainder.first value) <> kind ->
                        Error CandidatePageError.RemainderKindMismatch
                    | Some value when
                        Set.contains (CandidateRemainder.first value) seen
                        || Set.contains (CandidateRemainder.last value) seen
                        ->
                        let overlap =
                            if Set.contains (CandidateRemainder.first value) seen then
                                CandidateRemainder.first value
                            else
                                CandidateRemainder.last value

                        Error(CandidatePageError.OverlappingRemainder overlap)
                    | Some value when CandidateRemainder.count value > System.Int64.MaxValue - candidateCount ->
                        Error CandidatePageError.CountOverflow
                    | Some _
                    | None ->
                        Ok
                            { kindValue = kind
                              candidatesValue = candidates
                              candidateCountValue = candidateCount
                              remainderValue = remainder }

    let kind page = page.kindValue
    let candidates page = page.candidatesValue
    let candidateCount page = page.candidateCountValue
    let remainder page = page.remainderValue

[<RequireQualifiedAccess>]
type SelectionPolicyError =
    | TooManyKinds
    | DuplicateKind of CandidateKind
    | MissingKind of CandidateKind

[<RequireQualifiedAccess>]
type ContextSelectionMode = | OrderedPrefixes

type SelectionPolicy =
    internal
        { modeValue: ContextSelectionMode
          nameValue: NonBlankText
          kindsValue: CandidateKind list }

module SelectionPolicy =
    let tryCreate name kinds =
        let rec validate remaining seen =
            function
            | [] -> Ok()
            | _ when remaining = 0 -> Error SelectionPolicyError.TooManyKinds
            | head :: _ when Set.contains head seen -> Error(SelectionPolicyError.DuplicateKind head)
            | head :: tail -> validate (remaining - 1) (Set.add head seen) tail

        match validate 3 Set.empty kinds with
        | Error error -> Error error
        | Ok() ->
            [ CandidateKind.Goal; CandidateKind.History; CandidateKind.Memory ]
            |> List.tryFind (fun kind -> not (List.contains kind kinds))
            |> function
                | Some kind -> Error(SelectionPolicyError.MissingKind kind)
                | None ->
                    Ok
                        { modeValue = ContextSelectionMode.OrderedPrefixes
                          nameValue = name
                          kindsValue = kinds }

    let mode policy = policy.modeValue
    let name policy = policy.nameValue
    let kinds policy = policy.kindsValue

type GoalHeader =
    private
        { idValue: GoalId
          revisionValue: Revision
          statusValue: GoalStatus }

module GoalHeader =
    let ofGoal goal =
        { idValue = Goal.id goal
          revisionValue = Goal.revision goal
          statusValue = Goal.status goal }

    let id goal = goal.idValue
    let revision goal = goal.revisionValue
    let status goal = goal.statusValue

[<RequireQualifiedAccess>]
type ContextRequestError =
    | InvalidRequiredItemLimit
    | RequiredItemLimitExceeded
    | DuplicateRequiredItem of RequiredContextRef
    | EventThreadMismatch
    | DuplicatePage of CandidateKind
    | MissingPage of CandidateKind
    | UnexpectedPage of CandidateKind
    | CandidateDoesNotMatchCurrent of CandidateRef

type ContextRequest =
    internal
        { decisionValue: StateContent
          proposalFormatValue: StateContent
          threadValue: ThreadContext
          viewsValue: CurrentViews
          eventValue: AgentEvent
          capabilitiesValue: ContextCapabilities
          requiredItemsValue: RequiredContextItem list
          policyValue: SelectionPolicy
          pagesValue: CandidatePage list }

module ContextRequest =
    let private validateRequiredItems maximumItems items =
        if maximumItems < 0 then
            Error ContextRequestError.InvalidRequiredItemLimit
        else
            let rec validate remaining seen =
                function
                | [] -> Ok()
                | _ when remaining = 0 -> Error ContextRequestError.RequiredItemLimitExceeded
                | head :: _ when Set.contains (RequiredContextItem.reference head) seen ->
                    Error(ContextRequestError.DuplicateRequiredItem(RequiredContextItem.reference head))
                | head :: tail -> validate (remaining - 1) (Set.add (RequiredContextItem.reference head) seen) tail

            validate maximumItems Set.empty items

    let private validateCandidate views candidate =
        match candidate with
        | ContextCandidate.Goal goal ->
            match CurrentViews.findGoal (Goal.id goal) views with
            | Some current when current = goal -> Ok()
            | Some _
            | None -> Error(ContextRequestError.CandidateDoesNotMatchCurrent(CandidateRef.Goal(Goal.id goal)))
        | ContextCandidate.Memory memory ->
            match CurrentViews.findMemory (Memory.id memory) views with
            | Some current when current = memory -> Ok()
            | Some _
            | None -> Error(ContextRequestError.CandidateDoesNotMatchCurrent(CandidateRef.Memory(Memory.id memory)))
        | ContextCandidate.History _ -> Ok()

    let private validateCandidates views pages =
        let rec validatePage =
            function
            | [] -> Ok()
            | head :: tail ->
                match validateCandidate views head with
                | Error error -> Error error
                | Ok() -> validatePage tail

        let rec validate =
            function
            | [] -> Ok()
            | head :: tail ->
                match validatePage (CandidatePage.candidates head) with
                | Error error -> Error error
                | Ok() -> validate tail

        validate pages

    let private orderPages policy pages =
        let rec collect collected =
            function
            | [] -> Ok collected
            | head :: _ when Map.containsKey (CandidatePage.kind head) collected ->
                Error(ContextRequestError.DuplicatePage(CandidatePage.kind head))
            | head :: tail -> collect (Map.add (CandidatePage.kind head) head collected) tail

        match collect Map.empty pages with
        | Error error -> Error error
        | Ok byKind ->
            let expected = SelectionPolicy.kinds policy |> Set.ofList

            match
                byKind
                |> Map.toList
                |> List.tryFind (fun (kind, _) -> not (Set.contains kind expected))
            with
            | Some(kind, _) -> Error(ContextRequestError.UnexpectedPage kind)
            | None ->
                let rec order ordered =
                    function
                    | [] -> Ok(List.rev ordered)
                    | kind :: _ when not (Map.containsKey kind byKind) -> Error(ContextRequestError.MissingPage kind)
                    | kind :: tail -> order (Map.find kind byKind :: ordered) tail

                order [] (SelectionPolicy.kinds policy)

    let tryCreate
        maximumRequiredItems
        decision
        proposalFormat
        thread
        views
        event
        capabilities
        requiredItems
        policy
        pages
        =
        if AgentEvent.thread event <> ThreadContext.id thread then
            Error ContextRequestError.EventThreadMismatch
        else
            match validateRequiredItems maximumRequiredItems requiredItems with
            | Error error -> Error error
            | Ok() ->
                match orderPages policy pages with
                | Error error -> Error error
                | Ok orderedPages ->
                    match validateCandidates views orderedPages with
                    | Error error -> Error error
                    | Ok() ->
                        Ok
                            { decisionValue = decision
                              proposalFormatValue = proposalFormat
                              threadValue = thread
                              viewsValue = views
                              eventValue = event
                              capabilitiesValue = capabilities
                              requiredItemsValue = requiredItems |> List.sortBy RequiredContextItem.reference
                              policyValue = policy
                              pagesValue = orderedPages }

    let decision request = request.decisionValue
    let proposalFormat request = request.proposalFormatValue
    let thread request = request.threadValue
    let views request = request.viewsValue
    let event request = request.eventValue
    let capabilities request = request.capabilitiesValue
    let requiredItems request = request.requiredItemsValue
    let policy request = request.policyValue
    let pages request = request.pagesValue

[<Struct>]
type ContextUnits = private ContextUnits of int64

module ContextUnits =
    let internal ofNonNegative value = ContextUnits value
    let toInt64 (ContextUnits value) = value

[<RequireQualifiedAccess>]
type ContextCapacityLimit =
    | ContextUnits
    | RecordUnits
    | ResponseReserve
    | RecoveryReserve
    | ReadValues

[<RequireQualifiedAccess>]
type ContextCapacityError = InvalidLimit of ContextCapacityLimit

type ContextCapacity =
    internal
        { maximumContextUnitsValue: int64
          availableRecordUnitsValue: int64
          responseReserveValue: int64
          recoveryReserveValue: int64
          maxReadValuesValue: int }

module ContextCapacity =
    let tryCreate maximumContextUnits availableRecordUnits responseReserve recoveryReserve maxReadValues =
        if maximumContextUnits < 0L then
            Error(ContextCapacityError.InvalidLimit ContextCapacityLimit.ContextUnits)
        elif availableRecordUnits < 0L then
            Error(ContextCapacityError.InvalidLimit ContextCapacityLimit.RecordUnits)
        elif responseReserve < 0L then
            Error(ContextCapacityError.InvalidLimit ContextCapacityLimit.ResponseReserve)
        elif recoveryReserve < 0L then
            Error(ContextCapacityError.InvalidLimit ContextCapacityLimit.RecoveryReserve)
        elif maxReadValues < 0 then
            Error(ContextCapacityError.InvalidLimit ContextCapacityLimit.ReadValues)
        else
            Ok
                { maximumContextUnitsValue = maximumContextUnits
                  availableRecordUnitsValue = availableRecordUnits
                  responseReserveValue = responseReserve
                  recoveryReserveValue = recoveryReserve
                  maxReadValuesValue = maxReadValues }

type ContextAccounting =
    internal
        { baseRequiredUnitsValue: ContextUnits
          minimumContextUnitsValue: ContextUnits
          selectedCandidateUnitsValue: ContextUnits
          omissionUnitsValue: ContextUnits
          totalContextUnitsValue: ContextUnits
          responseReserveValue: ContextUnits
          recoveryReserveValue: ContextUnits }

module ContextAccounting =
    let minimumContextUnits accounting = accounting.minimumContextUnitsValue
    let omissionUnits accounting = accounting.omissionUnitsValue
    let totalContextUnits accounting = accounting.totalContextUnitsValue
    let responseReserve accounting = accounting.responseReserveValue
    let recoveryReserve accounting = accounting.recoveryReserveValue

[<RequireQualifiedAccess>]
type ContextSequenceItem =
    | Candidate of ContextCandidate
    | TriggeringEvent of AgentEvent

[<RequireQualifiedAccess>]
type ContextMeasurementPolicy = | LogicalUtf8V1

type ModelContext =
    internal
        { measurementPolicyValue: ContextMeasurementPolicy
          decisionValue: StateContent
          proposalFormatValue: StateContent
          threadValue: ThreadContext
          profileValue: Profile
          goalsValue: GoalHeader list
          capabilitiesValue: ContextCapabilities
          requiredItemsValue: RequiredContextItem list
          policyValue: SelectionPolicy
          selectedCandidatesValue: ContextCandidate list
          omissionsValue: ContextOmission list
          eventValue: AgentEvent
          currentReadSetValue: ContextReadSet
          accountingValue: ContextAccounting }

module ModelContext =
    let measurementPolicy context = context.measurementPolicyValue
    let decision context = context.decisionValue
    let proposalFormat context = context.proposalFormatValue
    let thread context = context.threadValue
    let profile context = context.profileValue
    let goals context = context.goalsValue
    let capabilities context = context.capabilitiesValue
    let requiredItems context = context.requiredItemsValue
    let policy context = context.policyValue
    let selectedCandidates context = context.selectedCandidatesValue
    let omissions context = context.omissionsValue
    let event context = context.eventValue
    let currentReadSet context = context.currentReadSetValue
    let accounting context = context.accountingValue

    let sequence context =
        (context.selectedCandidatesValue |> List.map ContextSequenceItem.Candidate)
        @ [ ContextSequenceItem.TriggeringEvent context.eventValue ]

[<RequireQualifiedAccess>]
type ContextBuildError =
    | MeasurementOverflow
    | MinimumContextTooLarge of required: ContextUnits * available: ContextUnits
    | RecordReserveUnavailable of required: ContextUnits * available: ContextUnits
    | InvalidCurrentReadSet of ContextReadSetError
