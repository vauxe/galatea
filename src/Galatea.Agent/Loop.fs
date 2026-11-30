namespace Galatea.Agent

open System
open System.IO
open System.Text.Json

module internal ToolArguments =
    let rec private validPropertyNames (element: JsonElement) =
        match element.ValueKind with
        | JsonValueKind.Object ->
            element.EnumerateObject()
            |> Seq.forall (fun property ->
                // JsonDocument parses escapes before checking whether a property name decodes as UTF-16.
                let name =
                    try
                        ValueSome property.Name
                    with :? InvalidOperationException ->
                        ValueNone

                name.IsSome && validPropertyNames property.Value)
        | JsonValueKind.Array -> element.EnumerateArray() |> Seq.forall validPropertyNames
        | _ -> true

    let parse tool decode (arguments: string) =
        let error = Error $"%s{tool} arguments must be a JSON object."

        try
            use document = JsonDocument.Parse arguments
            let root = document.RootElement

            if root.ValueKind = JsonValueKind.Object && validPropertyNames root then
                decode root
            else
                error
        with
        | :? JsonException -> error
        | :? ArgumentException as failure when (failure.InnerException :? Text.EncoderFallbackException) -> error

    let tryText (value: JsonElement) =
        if value.ValueKind = JsonValueKind.String then
            try
                JsonSerializer.Deserialize<string>(value) |> Option.ofObj
            with :? JsonException ->
                None
        else
            None

    let text (root: JsonElement) (name: string) =
        match root.TryGetProperty name with
        | true, value -> tryText value
        | _ -> None

    let requiredText tool root name =
        match text root name with
        | Some value -> Ok value
        | None -> Error $"%s{tool} requires a string '%s{name}'."

/// Pure decisions of the Session loop. The host performs the effects they describe.
module Loop =
    let compactionInstructions =
        """Write a concise continuation summary with these sections:

## Goal
The user's request and acceptance criteria.

## Decisions and constraints
Agreed choices, rules, and dead ends to avoid repeating.

## Progress
Completed work, key errors, and the current state.

## Next steps
Remaining tasks in order.

Keep exact file paths, identifiers, commands, and short code snippets where they matter. Respond with the summary text only and do not call any tools."""

    let textOf parts =
        parts
        |> List.choose (function
            | Part.Text text -> Some text
            | _ -> None)
        |> String.concat ""

    let internal recentTouchedFiles limit target (path: Message list) =
        path
        |> List.rev
        |> Seq.collect (fun message ->
            match message.body with
            | MessageBody.Assistant turn -> List.rev turn.calls
            | _ -> [])
        |> Seq.choose target
        |> Seq.distinct
        |> Seq.truncate limit
        |> Seq.toList

    /// A step is needed when the path ends with input or a tool result the model has not seen.
    let needsStep =
        function
        | Some(MessageBody.Input _)
        | Some(MessageBody.Result _) -> true
        | Some(MessageBody.Assistant _)
        | Some(MessageBody.Summary _)
        | Some(MessageBody.Notice _)
        | None -> false

    let completeToolHistory (messages: Message list) =
        let rec walk pending remaining =
            match remaining with
            | [] -> Set.isEmpty pending
            | message :: rest ->
                match message.body with
                | MessageBody.Assistant turn when Set.isEmpty pending ->
                    let calls = turn.calls |> List.map _.id |> Set.ofList
                    calls.Count = turn.calls.Length && walk calls rest
                | MessageBody.Result(id, _) when Set.contains id pending -> walk (Set.remove id pending) rest
                | MessageBody.Result _ -> false
                | _ -> Set.isEmpty pending && walk Set.empty rest

        walk Set.empty messages

    let budgetSpent (session: Session) =
        session.budget
        |> Option.exists (fun budget -> Usage.spent session.spent >= budget)

    let isConcurrencySafe (kind: ToolKind) : bool =
        match kind with
        | ToolKind.Read
        | ToolKind.Agent
        | ToolKind.Harness -> true
        | ToolKind.Edit
        | ToolKind.Shell
        | ToolKind.External -> false

    let toolBatches (isSafe: 'a -> bool) (calls: 'a list) : ('a list * bool) list =
        let add call batches =
            match isSafe call, batches with
            | true, (run, true) :: rest -> (call :: run, true) :: rest
            | safe, _ -> ([ call ], safe) :: batches

        List.foldBack add calls []

    /// Input after the last assistant turn: the request a compaction must keep verbatim.
    let trailingInputs (path: Message list) =
        path
        |> List.rev
        |> List.takeWhile (fun message ->
            match message.body with
            | MessageBody.Input _ -> true
            | _ -> false)
        |> List.rev

    /// The user's latest requests, oldest first, for the `Auto` classifier.
    let userRequests count (path: Message list) =
        path
        |> List.choose (fun message ->
            match message.body with
            | MessageBody.Input(Source.User, parts) -> Some(textOf parts)
            | _ -> None)
        |> List.rev
        |> List.truncate count
        |> List.rev

    /// The delay before retrying a failed request, or None when it must not be retried.
    /// Only rate limits and outages that did not start generation are retried.
    let retryWait (error: ProviderError) (delay: TimeSpan) =
        match error.kind with
        | ProviderErrorKind.RateLimit
        | ProviderErrorKind.Unavailable when not error.started ->
            match error.retryAfter with
            | Some after when after > delay -> Some(min after (TimeSpan.FromSeconds 60.))
            | _ -> Some delay
        | _ -> None

    let jitteredRetryWait sample (error: ProviderError) delay =
        let cap = TimeSpan.FromSeconds 60.

        retryWait error delay
        |> Option.map (fun _ ->
            let local =
                if delay <= TimeSpan.Zero then
                    TimeSpan.Zero
                else
                    min cap (delay * (0.75 + 0.5 * sample))

            match error.retryAfter with
            | Some after -> max local (min after cap)
            | None -> local)

    /// A classifier verdict as a permission decision. A block or a failure opens a prompt.
    let classified (verdict: Result<Verdict * Usage, string>) =
        match verdict with
        | Ok(Verdict.Allow, usage) -> Decision.Allow, Some usage
        | Ok(Verdict.Block, usage) -> Decision.Ask, Some usage
        | Error _ -> Decision.Ask, None

    let describeOutcome (task: TaskRecord) outcome =
        let (TaskId id) = task.id
        let header = Part.Text $"Task %s{id} (%s{task.name}) finished."

        match outcome with
        | Outcome.Returned parts -> header :: parts
        | Outcome.Failed text -> [ header; Part.Text("Failed: " + text) ]
        | Outcome.Denied text -> [ header; Part.Text("Denied: " + text) ]
        | Outcome.Cancelled -> [ header; Part.Text "Cancelled before it started." ]
        | Outcome.Unknown text -> [ header; Part.Text("Result unknown: " + text) ]

    let callFreeCompletion stop =
        match stop with
        | StopReason.Natural -> Ok()
        | StopReason.ToolUse -> Error "The model turn stopped incomplete with tool use but no calls."
        | StopReason.OutputLimit -> Error "The model turn stopped incomplete because it reached the output limit."
        | StopReason.ContextLimit -> Error "The model turn stopped incomplete because it reached the context limit."
        | StopReason.Other reason -> Error("The model turn stopped incomplete: " + reason + ".")

    /// A finished child Session's answer, from the last message of its path.
    let childOutcome (last: MessageBody option) =
        match last with
        | Some(MessageBody.Assistant turn) ->
            match callFreeCompletion turn.stop with
            | Ok() -> Outcome.Returned [ Part.Text(textOf turn.parts) ]
            | Error reason ->
                let partial = textOf turn.parts

                Outcome.Failed(
                    reason
                    + (if String.IsNullOrWhiteSpace partial then
                           ""
                       else
                           "\n\n" + partial)
                )
        | Some(MessageBody.Notice text) -> Outcome.Failed text
        | _ -> Outcome.Failed "The child agent stopped without an answer."

    /// The question and optional choices of an `ask_user` call, within the bounds clients can display.
    let askUser (arguments: string) =
        let decode (root: JsonElement) =
            let options =
                match root.TryGetProperty "options" with
                | true, value when value.ValueKind = JsonValueKind.Array ->
                    value.EnumerateArray()
                    |> Seq.choose ToolArguments.tryText
                    |> Seq.filter (String.IsNullOrWhiteSpace >> not)
                    |> Seq.distinct
                    |> List.ofSeq
                | _ -> []

            match ToolArguments.text root "question" with
            | Some question when String.IsNullOrWhiteSpace question -> Error "ask_user needs a nonempty 'question'."
            | Some question when question.Length > 8_000 -> Error "ask_user questions are limited to 8,000 characters."
            | Some _ when options.Length > 6 -> Error "ask_user offers at most 6 options."
            | Some _ when options |> List.exists (fun option -> option.Length > 60) ->
                Error "ask_user options are limited to 60 characters each."
            | Some question -> Ok(question, options)
            | None -> Error "ask_user needs a nonempty 'question'."

        ToolArguments.parse BuiltInTool.AskUser decode arguments

    /// Text parts longer than the inline limit become saved files with a preview.
    /// Returns the replacement outcome and the files to write, relative to the Session directory.
    let saveLarge inlineChars (TaskId id) outcome =
        match outcome with
        | Outcome.Returned parts ->
            let folded =
                parts
                |> List.mapi (fun index part ->
                    match part with
                    | Part.Text text when text.Length > inlineChars ->
                        let relative = Path.Combine("results", $"%s{id}-%d{index}.txt")

                        Part.Saved(FileRef relative, TextBoundary.prefix (min 2_000 inlineChars) text),
                        Some(relative, text)
                    | other -> other, None)

            Outcome.Returned(List.map fst folded), List.choose snd folded
        | other -> other, []

    let offered maxDepth depth (builtins: ToolSpec list) (adapters: ToolSpec list) (settings: Settings) =
        adapters @ builtins
        |> List.filter (fun spec -> settings.tools.Contains spec.name)
        |> List.filter (fun spec ->
            match spec.name with
            | BuiltInTool.Agent
            | BuiltInTool.AgentSend -> depth < maxDepth
            | _ -> true)
        |> List.sortWith (fun a b -> StringComparer.Ordinal.Compare(a.name, b.name))

    /// The display state of a Session: closed, waiting while a permission prompt is open,
    /// running while its loop or any task is active, otherwise idle.
    let sessionState (session: Session) (tasks: TaskRecord list) stepping =
        let waiting =
            tasks
            |> List.filter (fun task -> TaskState.isWaiting task.state)
            |> List.map _.id

        let active =
            tasks
            |> List.exists (fun task ->
                task.state = TaskState.Running
                || task.state = TaskState.Pending
                || task.state = TaskState.Approved)

        if session.closed then
            SessionState.Closed
        elif not waiting.IsEmpty then
            SessionState.WaitingForUser waiting
        elif active || stepping then
            SessionState.Running
        else
            SessionState.Idle
