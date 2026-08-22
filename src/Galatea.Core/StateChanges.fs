namespace Galatea.Core

open System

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

type AgentContent = private AgentContent of ContentPart list

module AgentContent =
    let tryCreate limits content =
        match content with
        | [] -> Error StateContentError.Empty
        | _ ->
            ContentPart.validate limits content
            |> Result.mapError StateContentError.Invalid
            |> Result.map (fun () -> AgentContent content)

    let content (AgentContent value) = value

    let references (AgentContent value) =
        value
        |> List.choose (function
            | ContentPart.Media reference
            | ContentPart.Reference reference -> Some reference
            | ContentPart.Text _ -> None)

[<RequireQualifiedAccess>]
type GoalStatus =
    | Active
    | Deferred of reason: NonBlankText
    | Completed of reason: NonBlankText * evidence: Evidence
    | Retired of reason: NonBlankText

module GoalStatus =
    let isCurrent =
        function
        | GoalStatus.Active
        | GoalStatus.Deferred _ -> true
        | GoalStatus.Completed _
        | GoalStatus.Retired _ -> false

type Profile = private { contentValue: AgentContent }

module Profile =
    let create content = { contentValue = content }

    let content profile = profile.contentValue

type Goal =
    private
        { idValue: GoalId
          contentValue: AgentContent
          statusValue: GoalStatus }

module Goal =
    let create id content status =
        { idValue = id
          contentValue = content
          statusValue = status }

    let id goal = goal.idValue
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
        { contentValue: AgentContent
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
          bodyValue: MemoryBody
          pinValue: MemoryPin }

module Memory =
    let create id body pin =
        { idValue = id
          bodyValue = body
          pinValue = pin }

    let id memory = memory.idValue
    let body memory = memory.bodyValue
    let pin memory = memory.pinValue
