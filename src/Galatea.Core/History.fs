module Galatea.Core.History

open System.Collections.Generic

// A rewind only pops entries. Each entry can be pushed and popped at most once.
let internal newestFirst entries =
    ([], entries)
    ||> List.fold (fun path entry ->
        match entry.event with
        | Event.Rewind target -> List.skipWhile (fun e -> e.seq > target) path
        | (Event.Input _ | Event.ModelTurn _ | Event.ToolResult _ | Event.Compaction _) -> entry :: path)

let activePath entries = newestFirst entries |> List.rev

let internal calls blocks =
    blocks
    |> List.choose (function
        | TurnBlock.Call call -> Some call
        | TurnBlock.Content _ -> None)

let internal repairTail newest =
    let paired = HashSet<string>()

    let rec missing =
        function
        | [] -> []
        | entry :: rest ->
            match entry.event with
            | Event.ToolResult r ->
                paired.Add r.callId |> ignore
                missing rest
            | Event.ModelTurn(TurnContent.ToolCalls blocks, _) ->
                let output =
                    errorOutput "[Interrupted: execution did not complete; inspect workspace/git before retrying]"

                [
                    for call in calls blocks do
                        if paired.Add call.id then
                            Event.ToolResult { callId = call.id; output = output }
                ]
            | Event.ModelTurn((TurnContent.FinalText _ | TurnContent.Refused _ | TurnContent.Truncated _), _)
            | (Event.Input _ | Event.Compaction _ | Event.Rewind _) -> []

    missing newest

let repair entries = newestFirst entries |> repairTail

let internal settled includeCompactions (path: Entry list) =
    let pending = HashSet<string>()
    let mutable isSettled = false

    let boundary e =
        match e.event with
        | Event.Input _ ->
            isSettled <- false
            false
        | Event.ModelTurn(TurnContent.ToolCalls blocks, _) ->
            isSettled <- false

            for call in calls blocks do
                pending.Add call.id |> ignore

            false
        | Event.ToolResult r when not (pending.Remove r.callId) -> false
        | Event.ToolResult _
        | Event.ModelTurn((TurnContent.FinalText _ | TurnContent.Refused _ | TurnContent.Truncated _), _) ->
            isSettled <- pending.Count = 0
            isSettled
        | Event.Compaction _ -> includeCompactions && isSettled && pending.Count = 0
        | Event.Rewind _ -> false

    path |> List.choose (fun e -> if boundary e then Some e.seq else None)

let settledCutpoints entries = activePath entries |> settled true

let isSettledCutpoint entries cutSeq =
    settledCutpoints entries |> List.contains cutSeq

let forkEntries entries cutSeq =
    let prefix = activePath entries |> List.takeWhile (fun e -> e.seq <= cutSeq)

    if not (List.contains cutSeq (settled true prefix)) then
        Error $"Sequence {cutSeq} is not a settled cutpoint."
    else
        let original = prefix |> List.map _.seq |> List.toArray

        let copy index entry =
            let event =
                match entry.event with
                | Event.Compaction(upto, summary, usage) ->
                    // The insertion index in a rewind gap is the number of surviving entries through the cutoff.
                    let i = System.Array.BinarySearch(original, upto)
                    let count = if i < 0 then ~~~i else i + 1
                    Event.Compaction(int64 count, summary, usage)
                | (Event.Input _ | Event.ModelTurn _ | Event.ToolResult _ | Event.Rewind _) -> entry.event

            let n = int64 index + 1L
            { seq = n; event = event }

        Ok(List.mapi copy prefix)

let private findNote includeCovered (newest: Entry list) =
    // Walk backwards so call order wins over completion order. IDs may recur in a later turn.
    let successes = HashSet<string>()
    let mutable cutoff = None
    let mutable result = None

    let note =
        function
        | TurnBlock.Call call when call.name = "note" && successes.Contains call.id ->
            try
                use doc =
                    System.Text.Json.JsonDocument.Parse(
                        call.args,
                        System.Text.Json.JsonDocumentOptions(AllowDuplicateProperties = false)
                    )

                match doc.RootElement.TryGetProperty "content" with
                | true, value -> Option.ofObj (value.GetString())
                | false, _ -> None
            with
            | :? System.Text.Json.JsonException
            | :? System.InvalidOperationException -> None
        | TurnBlock.Call _
        | TurnBlock.Content _ -> None

    for entry in newest do
        if result.IsNone && entry.seq > defaultArg cutoff 0L then
            match entry.event with
            | Event.Compaction(upto, _, _) ->
                if not includeCovered && cutoff.IsNone then
                    cutoff <- Some upto
            | Event.ToolResult r ->
                if not r.output.isError then
                    successes.Add r.callId |> ignore
            | Event.ModelTurn(TurnContent.ToolCalls blocks, _) ->
                result <- List.rev blocks |> List.tryPick note
                successes.Clear()
            | Event.ModelTurn((TurnContent.FinalText _ | TurnContent.Truncated _ | TurnContent.Refused _), _)
            | Event.Input _
            | Event.Rewind _ -> successes.Clear()

    result

let latestNote newest = findNote false newest

// Carry the note directly from the immutable path even across successive summaries.
let carryNote newest upto (text: string) =
    let covered = List.skipWhile (fun e -> e.seq > upto) newest

    match findNote true covered with
    | Some note when not (text.Contains(note, System.StringComparison.Ordinal)) ->
        text + "\nLatest successful note:\n" + note
    | Some _
    | None -> text
