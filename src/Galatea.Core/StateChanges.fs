namespace Galatea.Core

open System

[<RequireQualifiedAccess>]
type RevisionError = | Negative

[<RequireQualifiedAccess>]
type RevisionAdvanceError = | Exhausted

[<Struct>]
type Revision = private Revision of int64

module Revision =
    let initial = Revision 0L

    let tryCreate value =
        if value < 0L then
            Error RevisionError.Negative
        else
            Ok(Revision value)

    let next (Revision value) =
        if value = Int64.MaxValue then
            Error RevisionAdvanceError.Exhausted
        else
            Ok(Revision(value + 1L))

    let toInt64 (Revision value) = value

[<Struct>]
type NonBlankText = private NonBlankText of ExactText

[<RequireQualifiedAccess>]
type NonBlankTextError = | Blank

module NonBlankText =
    let tryCreate text =
        if String.IsNullOrWhiteSpace(ExactText.value text) then
            Error NonBlankTextError.Blank
        else
            Ok(NonBlankText text)

    let text (NonBlankText value) = value

[<RequireQualifiedAccess>]
type EvidenceRef =
    | Event of EventId
    | History of HistoryId
    | Content of ContentDigest

[<RequireQualifiedAccess>]
type EvidenceError =
    | InvalidLimit
    | Empty
    | LimitExceeded
    | Duplicate of EvidenceRef

type Evidence = private Evidence of EvidenceRef list

module Evidence =
    let tryCreate maximumReferences references =
        if maximumReferences < 1 then
            Error EvidenceError.InvalidLimit
        else
            let rec collect remaining seen collected =
                function
                | [] when List.isEmpty collected -> Error EvidenceError.Empty
                | [] -> Ok(Evidence(List.rev collected))
                | _ when remaining = 0 -> Error EvidenceError.LimitExceeded
                | head :: _ when Set.contains head seen -> Error(EvidenceError.Duplicate head)
                | head :: tail -> collect (remaining - 1) (Set.add head seen) (head :: collected) tail

            collect maximumReferences Set.empty [] references

    let references (Evidence values) = values

[<RequireQualifiedAccess>]
type StateContentError =
    | Empty
    | Invalid of ContentValidationError

type StateContent = private StateContent of AgentContent list

module StateContent =
    let tryCreate limits content =
        match content with
        | [] -> Error StateContentError.Empty
        | _ ->
            AgentContent.validate limits content
            |> Result.mapError StateContentError.Invalid
            |> Result.map (fun () -> StateContent content)

    let content (StateContent value) = value

[<RequireQualifiedAccess>]
type GoalStatus =
    | Active
    | Deferred of reason: NonBlankText
    | Completed of reason: NonBlankText * evidence: Evidence
    | Retired of reason: NonBlankText

module GoalStatus =
    let reason =
        function
        | GoalStatus.Active -> None
        | GoalStatus.Deferred reason
        | GoalStatus.Completed(reason, _)
        | GoalStatus.Retired reason -> Some reason

    let evidence =
        function
        | GoalStatus.Completed(_, evidence) -> Some evidence
        | GoalStatus.Active
        | GoalStatus.Deferred _
        | GoalStatus.Retired _ -> None

type Profile =
    private
        { revisionValue: Revision
          contentValue: StateContent }

module Profile =
    let create revision content =
        { revisionValue = revision
          contentValue = content }

    let revision profile = profile.revisionValue
    let content profile = profile.contentValue

type Goal =
    private
        { idValue: GoalId
          revisionValue: Revision
          contentValue: StateContent
          statusValue: GoalStatus }

module Goal =
    let create id revision content status =
        { idValue = id
          revisionValue = revision
          contentValue = content
          statusValue = status }

    let id goal = goal.idValue
    let revision goal = goal.revisionValue
    let content goal = goal.contentValue
    let status goal = goal.statusValue

[<Struct>]
type Confidence = private Confidence of decimal

[<RequireQualifiedAccess>]
type ConfidenceError = | OutOfRange

module Confidence =
    let tryCreate value =
        if value < 0M || value > 1M then
            Error ConfidenceError.OutOfRange
        else
            Ok(Confidence value)

    let value (Confidence value) = value

type InferenceMetadata =
    { confidence: Confidence
      uncertainty: NonBlankText }

type SummaryMetadata =
    { scope: NonBlankText
      knownOmissions: NonBlankText }

[<RequireQualifiedAccess>]
type MemoryKind =
    | Note
    | DirectStatement
    | Observation
    | Inference of InferenceMetadata
    | Summary of SummaryMetadata

type MemoryBody =
    private
        { contentValue: StateContent
          evidenceValue: Evidence
          kindValue: MemoryKind }

module MemoryBody =
    let create content evidence kind =
        { contentValue = content
          evidenceValue = evidence
          kindValue = kind }

    let content body = body.contentValue
    let evidence body = body.evidenceValue
    let kind body = body.kindValue

[<RequireQualifiedAccess>]
type MemoryPin =
    | Unpinned
    | Pinned

type Memory =
    private
        { idValue: MemoryItemId
          revisionValue: Revision
          bodyValue: MemoryBody
          pinValue: MemoryPin }

module Memory =
    let create id revision body pin =
        { idValue = id
          revisionValue = revision
          bodyValue = body
          pinValue = pin }

    let id memory = memory.idValue
    let revision memory = memory.revisionValue
    let body memory = memory.bodyValue
    let pin memory = memory.pinValue

[<RequireQualifiedAccess>]
type RetentionError =
    | InvalidLimit
    | Empty
    | LimitExceeded
    | Duplicate of HistoryId

type HistoryRetention =
    private
        { idValue: HistoryId
          expectedRevisionValue: Revision }

module HistoryRetention =
    let create id expectedRevision =
        { idValue = id
          expectedRevisionValue = expectedRevision }

    let id retention = retention.idValue
    let expectedRevision retention = retention.expectedRevisionValue

type RetentionChange = private RetentionChange of HistoryRetention list

module RetentionChange =
    let tryCreate maximumHistoryItems history =
        if maximumHistoryItems < 1 then
            Error RetentionError.InvalidLimit
        else
            let rec collect remaining seen collected =
                function
                | [] when List.isEmpty collected -> Error RetentionError.Empty
                | [] -> Ok(RetentionChange(List.rev collected))
                | _ when remaining = 0 -> Error RetentionError.LimitExceeded
                | head :: _ when Set.contains (HistoryRetention.id head) seen ->
                    Error(RetentionError.Duplicate(HistoryRetention.id head))
                | head :: tail ->
                    collect (remaining - 1) (Set.add (HistoryRetention.id head) seen) (head :: collected) tail

            collect maximumHistoryItems Set.empty [] history

    let history (RetentionChange values) = values

[<RequireQualifiedAccess>]
type StateChange =
    | ReplaceProfile of expectedRevision: Revision * content: StateContent
    | CreateGoal of content: StateContent
    | ReviseGoal of goalId: GoalId * expectedRevision: Revision * content: StateContent
    | ChangeGoalStatus of goalId: GoalId * expectedRevision: Revision * status: GoalStatus
    | CreateMemory of body: MemoryBody * pin: MemoryPin
    | ReviseMemory of memoryId: MemoryItemId * expectedRevision: Revision * body: MemoryBody
    | SetMemoryPin of memoryId: MemoryItemId * expectedRevision: Revision * pin: MemoryPin
    | RetireMemory of memoryId: MemoryItemId * expectedRevision: Revision
    | RetireHistoryDetail of RetentionChange
