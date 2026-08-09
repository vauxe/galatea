namespace Galatea.Core

module internal BoundedMap =
    let collect maximumItems keyOf valueOf limitError duplicateError items =
        let rec collect remaining values =
            function
            | [] -> Ok values
            | _ when remaining = 0 -> Error limitError
            | head :: _ when Map.containsKey (keyOf head) values -> Error(duplicateError (keyOf head))
            | head :: tail -> collect (remaining - 1) (Map.add (keyOf head) (valueOf head) values) tail

        collect maximumItems Map.empty items

[<RequireQualifiedAccess>]
type CurrentStateRef =
    | Profile
    | Goal of GoalId
    | Memory of MemoryItemId
    | History of HistoryId

type CurrentViewLimits = { maxGoals: int; maxMemoryItems: int }

[<RequireQualifiedAccess>]
type CurrentViewCollection =
    | Goals
    | MemoryItems

[<RequireQualifiedAccess>]
type CurrentViewsError =
    | InvalidLimit of CurrentViewCollection
    | LimitExceeded of CurrentViewCollection
    | DuplicateGoal of GoalId
    | DuplicateMemory of MemoryItemId

type CurrentViews =
    internal
        { profileValue: Profile
          goalValues: Map<GoalId, Goal>
          memoryValues: Map<MemoryItemId, Memory> }

module CurrentViews =
    let tryCreate limits profile goals memories =
        if limits.maxGoals < 0 then
            Error(CurrentViewsError.InvalidLimit CurrentViewCollection.Goals)
        elif limits.maxMemoryItems < 0 then
            Error(CurrentViewsError.InvalidLimit CurrentViewCollection.MemoryItems)
        else
            match
                BoundedMap.collect
                    limits.maxGoals
                    Goal.id
                    id
                    (CurrentViewsError.LimitExceeded CurrentViewCollection.Goals)
                    CurrentViewsError.DuplicateGoal
                    goals
            with
            | Error error -> Error error
            | Ok goalValues ->
                match
                    BoundedMap.collect
                        limits.maxMemoryItems
                        Memory.id
                        id
                        (CurrentViewsError.LimitExceeded CurrentViewCollection.MemoryItems)
                        CurrentViewsError.DuplicateMemory
                        memories
                with
                | Error error -> Error error
                | Ok memoryValues ->
                    Ok
                        { profileValue = profile
                          goalValues = goalValues
                          memoryValues = memoryValues }

    let profile state = state.profileValue

    let goals state =
        state.goalValues |> Map.toList |> List.map snd

    let memories state =
        state.memoryValues |> Map.toList |> List.map snd

    let findGoal id state = Map.tryFind id state.goalValues
    let findMemory id state = Map.tryFind id state.memoryValues
