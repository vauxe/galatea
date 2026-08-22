namespace Galatea.Runtime

open Galatea.Core

type AgentState =
    private
        { agentValue: AgentId
          defaultThreadValue: ThreadId
          viewsValue: CurrentViews
          profileRevisionValue: Revision
          goalRevisionsValue: Map<GoalId, Revision>
          memoryRevisionsValue: Map<MemoryItemId, Revision> }

module AgentState =

    let create agent defaultThread views =
        { agentValue = agent
          defaultThreadValue = defaultThread
          viewsValue = views
          profileRevisionValue = Revision.initial
          goalRevisionsValue =
            views
            |> CurrentViews.goals
            |> List.map (fun goal -> Goal.id goal, Revision.initial)
            |> Map.ofList
          memoryRevisionsValue =
            views
            |> CurrentViews.memories
            |> List.map (fun memory -> Memory.id memory, Revision.initial)
            |> Map.ofList }

    let agent state = state.agentValue
    let defaultThread state = state.defaultThreadValue
    let views state = state.viewsValue

    let private nextRevision current =
        current |> Option.defaultValue Revision.initial |> Revision.next

    let private updateRevisions keyOf oldValues newValues revisions =
        let oldById = oldValues |> List.map (fun value -> keyOf value, value) |> Map.ofList

        newValues
        |> List.fold
            (fun result value ->
                result
                |> Result.bind (fun updated ->
                    let id = keyOf value

                    match Map.tryFind id oldById with
                    | Some previous when previous = value -> Ok(Map.add id (Map.find id revisions) updated)
                    | _ ->
                        nextRevision (Map.tryFind id revisions)
                        |> Result.map (fun revision -> Map.add id revision updated)))
            (Ok Map.empty)

    let tryWithViews views (state: AgentState) =
        let profile = CurrentViews.profile views

        let profileRevision =
            if CurrentViews.profile state.viewsValue = profile then
                Ok state.profileRevisionValue
            else
                Revision.next state.profileRevisionValue

        let goalRevisions =
            updateRevisions
                Goal.id
                (CurrentViews.goals state.viewsValue)
                (CurrentViews.goals views)
                state.goalRevisionsValue

        let memoryRevisions =
            updateRevisions
                Memory.id
                (CurrentViews.memories state.viewsValue)
                (CurrentViews.memories views)
                state.memoryRevisionsValue

        match profileRevision, goalRevisions, memoryRevisions with
        | Ok nextProfile, Ok nextGoals, Ok nextMemories ->
            Ok
                { state with
                    viewsValue = views
                    profileRevisionValue = nextProfile
                    goalRevisionsValue = nextGoals
                    memoryRevisionsValue = nextMemories }
        | Error error, _, _
        | _, Error error, _
        | _, _, Error error -> Error error

    let withViews views state =
        tryWithViews views state
        |> Result.defaultWith (fun error -> invalidOp (sprintf "state revision failed: %A" error))

    let revision target state =
        match target with
        | StateMutationTarget.Profile -> Some state.profileRevisionValue
        | StateMutationTarget.Goal id -> Map.tryFind id state.goalRevisionsValue
        | StateMutationTarget.Memory id -> Map.tryFind id state.memoryRevisionsValue

    let selectedRevisions (context: ModelContext) state =
        [ yield StateMutationTarget.Profile, state.profileRevisionValue

          for goal in ModelContext.goals context do
              let id = Goal.id goal
              yield StateMutationTarget.Goal id, Map.find id state.goalRevisionsValue

          for memory in ModelContext.memories context do
              let id = Memory.id memory
              yield StateMutationTarget.Memory id, Map.find id state.memoryRevisionsValue ]

    let matches basis state =
        basis
        |> DecisionBasis.stateRevisions
        |> Map.forall (fun target expected -> revision target state = Some expected)

    let validate viewLimits state =
        CurrentViews.validate viewLimits state.viewsValue
        |> Result.bind (fun () ->
            let goals = state.viewsValue |> CurrentViews.goals |> List.map Goal.id |> Set.ofList

            let memories =
                state.viewsValue |> CurrentViews.memories |> List.map Memory.id |> Set.ofList

            if (state.goalRevisionsValue |> Map.keys |> Set.ofSeq) <> goals then
                Error CurrentViewsError.GoalIdentityMismatch
            elif (state.memoryRevisionsValue |> Map.keys |> Set.ofSeq) <> memories then
                Error CurrentViewsError.MemoryIdentityMismatch
            else
                Ok state)
