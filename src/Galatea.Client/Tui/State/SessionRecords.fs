namespace Galatea.Tui

open System
open Galatea.Protocol

[<RequireQualifiedAccess>]
type ModelStep =
    | Inactive
    | Streaming of after: string option

type ConversationBranch =
    {
        tip: string option
        parents: Set<string>
        abandoned: Set<string>
    }

/// The messages and tasks read for one Session, with its streaming model step.
[<NoComparison>]
type SessionRecords =
    {
        messages: Map<string, MessageSnapshot>
        tasks: Map<string, TaskSnapshot>
        liveTasks: Set<string>
        step: ModelStep
        timeline: Lazy<ConversationBranch * MessageSnapshot list>
        branch: Lazy<ConversationBranch>
        tools: Lazy<RecordProjection.ToolHistory>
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
        let tip =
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

        let path = tip |> Option.map (fun tip -> walk tip []) |> Option.defaultValue []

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

        {
            tip = tip |> Option.map _.id
            parents = parents
            abandoned = abandoned
        },
        chain

    let empty =
        let branch =
            {
                tip = None
                parents = Set.empty
                abandoned = Set.empty
            }

        {
            messages = Map.empty
            tasks = Map.empty
            liveTasks = Set.empty
            step = ModelStep.Inactive
            timeline = lazy (branch, [])
            branch = lazy branch
            tools = lazy RecordProjection.emptyTools
            position = 0L
        }

    let chain (records: SessionRecords) = snd records.timeline.Value

    let abandoned (records: SessionRecords) = records.branch.Value.abandoned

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
                    branch = lazy (fst view.Value)
                    tools = lazy (RecordProjection.toolHistory (snd view.Value) records.tasks)
                    position =
                        (records.position, messages)
                        ||> List.fold (fun latest message -> max latest message.sequence)
                }

    /// A newly appended record cannot repair an old parent link or change branch visibility.
    let addLiveMessage (message: MessageSnapshot) records =
        let updated = addMessages [ message ] records

        if message.sequence <= records.position || records.messages.ContainsKey message.id then
            updated, false
        else
            let previous = records.branch.Value

            let branch =
                if message.queued then
                    Some records.branch
                elif message.parent = previous.tip && not (previous.parents.Contains message.id) then
                    Some(
                        lazy
                            { previous with
                                tip = Some message.id
                                parents =
                                    message.parent
                                    |> Option.map previous.parents.Add
                                    |> Option.defaultValue previous.parents
                            }
                    )
                else
                    None

            match branch with
            | None -> updated, false
            | Some branch ->
                let tools =
                    match message.body with
                    | MessageContent.Assistant _
                    | MessageContent.Result _
                    | MessageContent.Input(InputSource.Task _, _, _) ->
                        let tools =
                            RecordProjection.addToolMessage records.tasks records.tools.Value message

                        lazy tools
                    | _ -> records.tools

                { updated with
                    branch = branch
                    tools = tools
                },
                true

    /// A task's states only advance; a history page read before a live update cannot move it back.
    let private progress =
        function
        | TaskRunState.Pending -> 0
        | TaskRunState.Waiting -> 1
        | TaskRunState.Running -> 2
        | TaskRunState.Done _ -> 3

    let addTasks (tasks: TaskSnapshot list) (records: SessionRecords) =
        let known, live, changed =
            ((records.tasks, records.liveTasks, Set.empty), tasks)
            ||> List.fold (fun (known, live, changed) task ->
                match known.TryFind task.id with
                | Some current when current = task || progress current.state > progress task.state ->
                    known, live, changed
                | _ ->
                    let live =
                        if task.state.settled then
                            live.Remove task.id
                        else
                            live.Add task.id

                    known.Add(task.id, task), live, changed.Add task.id)

        if changed.IsEmpty then
            records
        else
            let tools =
                lazy
                    (changed
                     |> Set.fold
                         (fun tools id -> RecordProjection.updateToolTask (records.tasks.TryFind id) known[id] tools)
                         records.tools.Value)

            { records with
                tasks = known
                liveTasks = live
                tools = tools
            }

    let itemsMatching includeRecord (records: SessionRecords) =
        RecordProjection.itemsWithTools includeRecord (chain records) records.tasks records.tools.Value

    let items records = itemsMatching (fun _ -> true) records

    let private affectedMessage message before =
        match message.body with
        | MessageContent.Assistant(_, _, _ :: _)
        | MessageContent.Result _
        | MessageContent.Input(InputSource.Task _, _, _) ->
            RecordProjection.affectedTools message before.tools.Value before.tasks
        | _ -> []

    let private toolItems records targets =
        if List.isEmpty targets then
            []
        else
            RecordProjection.toolItems records.tasks records.tools.Value targets

    let internal liveMessageItems message before after =
        RecordProjection.messageItems message
        @ toolItems after (affectedMessage message before)

    let private affectedTask (task: TaskSnapshot) before after =
        let target records value =
            RecordProjection.taskIssuer value records.tools.Value
            |> Option.map (fun owner -> owner, value.call_id)

        [
            yield! before.tasks.TryFind task.id |> Option.bind (target before) |> Option.toList
            yield! target after after.tasks[task.id] |> Option.toList
        ]

    let internal liveTaskItems task before after =
        toolItems after (affectedTask task before after)

    /// Reuse live indexing only for a batch that provably extends the retained branch.
    let internal tryAppendHistory messages tasks records =
        let rec append before entries affected (remaining: MessageSnapshot list) =
            match remaining with
            | [] ->
                let after = addTasks tasks before

                let affected =
                    (affected, tasks)
                    ||> List.fold (fun targets task ->
                        if before.tasks.TryFind task.id = after.tasks.TryFind task.id then
                            targets
                        else
                            affectedTask task before after @ targets)

                Some(after, (List.rev entries |> List.concat) @ toolItems after affected)
            | message :: rest when before.messages.TryFind message.id = Some message ->
                append before entries affected rest
            | message :: rest when not message.queued ->
                let after, appended = addLiveMessage message before

                if appended then
                    append
                        after
                        (RecordProjection.messageItems message :: entries)
                        (affectedMessage message before @ affected)
                        rest
                else
                    None
            | _ -> None

        append records [] [] messages

    let call (records: SessionRecords) (task: TaskSnapshot) =
        RecordProjection.taskCall (RecordProjection.taskIssuer task records.tools.Value) task
