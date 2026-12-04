namespace Galatea.Tui

open System
open Galatea.Protocol

[<RequireQualifiedAccess>]
type ModelStep =
    | Inactive
    | Streaming of after: string option

/// The messages and tasks read for one Session, with its streaming model step.
type SessionRecords =
    {
        messages: Map<string, MessageSnapshot>
        tasks: Map<string, TaskSnapshot>
        liveTasks: Set<string>
        step: ModelStep
        timeline: Lazy<MessageSnapshot list * Set<string> * MessageSnapshot list>
        issuingTurns: Lazy<Map<string, MessageSnapshot> * Map<string, MessageSnapshot>>
        position: int64
    }

module SessionRecords =
    let private timeline (messages: Map<string, MessageSnapshot>) =
        let attached, queued =
            messages
            |> Map.values
            |> List.ofSeq
            |> List.partition (fun message -> not message.queued)

        let parents = attached |> List.choose _.parent |> Set.ofList

        let ancestry =
            System.Collections.Generic.Dictionary<string, bool>(StringComparer.Ordinal)

        let parentOf (message: MessageSnapshot) =
            message.parent
            |> Option.bind messages.TryFind
            |> Option.filter (fun parent -> not parent.queued)

        let rec walk (message: MessageSnapshot) acc =
            if ancestry.TryAdd(message.id, true) then
                let acc = message :: acc

                match parentOf message with
                | Some parent -> walk parent acc
                | None -> acc
            else
                acc

        // Sequence orders arrivals. Parent links order the path even when earlier input was attached later.
        let path =
            attached
            |> List.fold
                (fun latest message ->
                    if parents.Contains message.id then
                        latest
                    else
                        match latest with
                        | Some prior when (prior.sequence, prior.id) >= (message.sequence, message.id) -> latest
                        | _ -> Some message)
                None
            |> Option.map (fun tip -> walk tip [])
            |> Option.defaultValue []

        let onPath = path |> List.map _.id |> Set.ofList

        let rec joinsPath (message: MessageSnapshot) seen =
            match ancestry.TryGetValue message.id with
            | true, reachesPath -> reachesPath, seen
            | _ ->
                ancestry[message.id] <- false

                match parentOf message with
                | Some parent -> joinsPath parent (message.id :: seen)
                | None -> false, message.id :: seen

        let abandoned, detached =
            ((Set.empty, []), attached)
            ||> List.fold (fun (abandoned, detached) message ->
                if onPath.Contains message.id then
                    abandoned, detached
                else
                    let reachesPath, seen = joinsPath message []

                    for id in seen do
                        ancestry[id] <- reachesPath

                    if reachesPath then
                        Set.add message.id abandoned, detached
                    else
                        abandoned, message :: detached)

        let rec merge (path: MessageSnapshot list) (detached: MessageSnapshot list) acc =
            match path, detached with
            | next :: _, earlier :: rest when earlier.sequence < next.sequence -> merge path rest (earlier :: acc)
            | next :: rest, _ -> merge rest detached (next :: acc)
            | [], remaining -> List.rev acc @ remaining

        let order (message: MessageSnapshot) = message.sequence, message.id
        let chain = merge path (List.sortBy order detached) [] @ List.sortBy order queued

        path, abandoned, chain

    let private issuingTurns (chain: MessageSnapshot list) =
        let mutable assistant = None
        let mutable calls = Map.empty
        let mutable tasks = Map.empty

        for message in chain do
            match message.body with
            | MessageContent.Assistant(_, _, toolCalls) ->
                assistant <- Some message

                for call in toolCalls do
                    calls <- Map.add call.id message calls
            | MessageContent.Result(call, ToolReply.Started task) ->
                match calls.TryFind call, assistant with
                | Some issuer, Some turn when issuer.id = turn.id -> tasks <- Map.add task issuer tasks
                | _ -> ()
            | _ -> ()

        calls, tasks

    let empty =
        {
            messages = Map.empty
            tasks = Map.empty
            liveTasks = Set.empty
            step = ModelStep.Inactive
            timeline = lazy ([], Set.empty, [])
            issuingTurns = lazy (Map.empty, Map.empty)
            position = 0L
        }

    let chain (records: SessionRecords) =
        let _, _, chain = records.timeline.Value
        chain

    let abandoned (records: SessionRecords) =
        let _, abandoned, _ = records.timeline.Value
        abandoned

    let addMessages (messages: MessageSnapshot list) (records: SessionRecords) =
        if messages.IsEmpty then
            records
        else
            let updated =
                (records.messages, messages)
                ||> List.fold (fun known message ->
                    match known.TryFind message.id with
                    | Some previous when (not previous.queued && message.queued) || previous = message -> known
                    | _ -> known.Add(message.id, message))

            if obj.ReferenceEquals(updated, records.messages) then
                records
            else
                let view = lazy (timeline updated)

                { records with
                    messages = updated
                    timeline = view
                    issuingTurns = lazy (let _, _, chain = view.Value in issuingTurns chain)
                    position =
                        (records.position, messages)
                        ||> List.fold (fun latest message -> max latest message.sequence)
                }

    /// A task's states only advance; a history page read before a live update cannot move it back.
    let private progress =
        function
        | TaskRunState.Pending -> 0
        | TaskRunState.Waiting -> 1
        | TaskRunState.Running -> 2
        | TaskRunState.Done _ -> 3

    let addTasks (tasks: TaskSnapshot list) (records: SessionRecords) =
        let known, live =
            ((records.tasks, records.liveTasks), tasks)
            ||> List.fold (fun (known, live) task ->
                match known.TryFind task.id with
                | Some current when progress current.state > progress task.state -> known, live
                | _ ->
                    let live =
                        if task.state.settled then
                            live.Remove task.id
                        else
                            live.Add task.id

                    known.Add(task.id, task), live)

        { records with
            tasks = known
            liveTasks = live
        }

    let itemsMatching includeRecord (records: SessionRecords) =
        RecordProjection.itemsMatching includeRecord (chain records) (records.tasks |> Map.values |> List.ofSeq)

    let items records = itemsMatching (fun _ -> true) records

    let call (records: SessionRecords) (task: TaskSnapshot) =
        let byCall, byTask = records.issuingTurns.Value

        let issuing =
            byTask.TryFind task.id
            |> Option.orElseWith (fun () -> byCall.TryFind task.call_id)

        RecordProjection.taskCall issuing task
