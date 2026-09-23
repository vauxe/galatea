namespace Galatea.Core

open System

[<RequireQualifiedAccess>]
type CheckVerdict =
    | Pass
    | Fail
    | Unknown

type CheckEvidence =
    { call: CallId
      position: int64
      requirement: string
      version: ContentDigest option
      verdict: CheckVerdict }

type CheckReport =
    { requirement: string
      version: ContentDigest option
      verdict: CheckVerdict
      details: AgentContent }

type ReviewSubject =
    { requirement: string
      version: ContentDigest }

type GoalDefinition =
    { objective: ExactText
      requiredChecks: Set<string>
      deadline: Instant option }

[<RequireQualifiedAccess>]
type GoalState =
    | Active
    | Waiting
    | Completed
    | Failed
    | Cancelled

type Goal =
    { revision: int64
      source: InputId
      definition: GoalDefinition
      state: GoalState
      reason: ExactText
      versions: Map<string, ContentDigest>
      evidence: CallId list
      lastAssessment: AttemptId option
      waitingFor: CallId list
      noProgress: int
      progressThrough: int64 }

type GoalAssessment =
    { revision: int64
      assessedAttempt: AttemptId
      guidance: InputId list
      evidence: CheckEvidence list
      results: (CallId * int64) list
      pending: CallId list }

[<RequireQualifiedAccess>]
type GoalAction =
    | Continue of nextAction: ExactText
    | Wait of needs: ExactText
    | Complete of versions: Map<string, ContentDigest> * evidence: CallId list
    | Fail

type GoalDecision =
    { action: GoalAction
      reason: ExactText
      progress: CallId list
      relevant: CallId list }

module Goals =
    let isOpen goal =
        goal.state = GoalState.Active || goal.state = GoalState.Waiting

    let validateDefinition (available: Set<string>) (definition: GoalDefinition) =
        if String.IsNullOrWhiteSpace(ExactText.value definition.objective) then
            Error "A goal requires an objective."
        elif not (Set.isSubset definition.requiredChecks available) then
            Error "Every required check must be configured."
        elif definition.deadline |> Option.exists (fun (Instant value) -> value < 0L) then
            Error "A goal deadline must be a UTC instant."
        else
            Ok()

    let validateDecision
        (goal: Goal)
        (evidence: CheckEvidence list)
        (availableResults: Set<CallId>)
        (pending: Set<CallId>)
        (decision: GoalDecision)
        =
        if not (isOpen goal) then
            Error "This goal has ended."
        elif String.IsNullOrWhiteSpace(ExactText.value decision.reason) then
            Error "A goal decision requires a reason."
        elif not (Set.isSubset (Set.ofList decision.progress) availableResults) then
            Error "Progress must cite recorded results."
        elif not (Set.isSubset (Set.ofList decision.relevant) pending) then
            Error "Relevant unfinished work must name pending Calls."
        else
            match decision.action with
            | GoalAction.Continue next
            | GoalAction.Wait next when String.IsNullOrWhiteSpace(ExactText.value next) ->
                Error "Continuation or waiting must name what is needed next."
            | GoalAction.Complete(versions, selected) ->
                let selectedSet = Set.ofList selected

                let selectedEvidence =
                    evidence |> List.filter (fun item -> Set.contains item.call selectedSet)

                let satisfied name =
                    match Map.tryFind name versions with
                    | None -> false
                    | Some version ->
                        evidence
                        |> List.filter (fun item ->
                            item.requirement = name && (item.version = Some version || item.version.IsNone))
                        |> List.sortByDescending _.position
                        |> List.tryHead
                        |> Option.exists (fun item ->
                            item.verdict = CheckVerdict.Pass
                            && item.version = Some version
                            && Set.contains item.call selectedSet)

                if not decision.relevant.IsEmpty then
                    Error "Relevant unfinished work prevents completion."
                elif
                    selectedSet.Count <> selected.Length
                    || selectedEvidence.Length <> selected.Length
                then
                    Error "Completion must cite distinct available check results."
                elif goal.definition.requiredChecks |> Set.exists (satisfied >> not) then
                    Error "Required checks must pass for the reported output version."
                else
                    Ok()
            | _ -> Ok()
