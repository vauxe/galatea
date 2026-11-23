namespace Galatea.Agent

open System
open System.IO
open System.Text.Json

module internal ToolArguments =
    let parse tool decode (arguments: string) =
        let error = Error $"%s{tool} arguments must be a JSON object."

        try
            use document = JsonDocument.Parse arguments
            let root = document.RootElement

            if root.ValueKind = JsonValueKind.Object then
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

Keep exact file paths, identifiers, commands, and short code snippets where they matter."""

    let private transcriptPart =
        function
        | Part.Text text -> text
        | Part.Saved(FileRef path, preview) -> $"[saved: %s{path}]\n%s{preview}"
        | Part.Image(FileRef path, mediaType) -> $"[image: %s{path} (%s{mediaType})]"

    let private transcriptParts parts =
        parts |> List.map transcriptPart |> List.filter (String.IsNullOrEmpty >> not)

    let private transcriptOutcome =
        function
        | Outcome.Returned parts -> transcriptParts parts
        | Outcome.Failed text -> [ "[failed]"; text ]
        | Outcome.Denied text -> [ "[denied]"; text ]
        | Outcome.Cancelled -> [ "[cancelled]" ]
        | Outcome.Unknown text -> [ "[unknown]"; text ]

    let private transcriptSource =
        function
        | Source.User -> "user"
        | Source.Agent(SessionId id) -> "agent:" + id
        | Source.Task(TaskId id) -> "task:" + id
        | Source.Harness name -> "harness:" + name

    let formatTranscript (messages: Message list) : string =
        messages
        |> List.mapi (fun index message ->
            let role, lines =
                match message.body with
                | MessageBody.Input(source, parts) -> transcriptSource source, transcriptParts parts
                | MessageBody.Assistant turn ->
                    let calls =
                        turn.calls
                        |> List.map (fun call -> $"[tool_call %s{call.id}: %s{call.name} %s{call.arguments}]")

                    "assistant", transcriptParts turn.parts @ calls
                | MessageBody.Result(callId, reply) ->
                    let output =
                        match reply with
                        | TaskReply.Finished outcome -> transcriptOutcome outcome
                        | TaskReply.Started(TaskId id, FileRef path) -> [ $"[started %s{id}: %s{path}]" ]

                    "tool", $"[tool_result %s{callId}]" :: output
                | MessageBody.Summary text -> "summary", [ "[summary]"; text ]
                | MessageBody.Notice text -> "notice", [ "[notice]"; text ]

            let (MessageId id) = message.id
            let timestamp = message.at.ToString("O")
            let header = $"### [%d{index + 1}] %s{role} (%s{id}, %s{timestamp})"
            String.concat "\n" (header :: lines))
        |> String.concat "\n\n"

    let textOf parts =
        parts
        |> List.choose (function
            | Part.Text text -> Some text
            | _ -> None)
        |> String.concat ""

    let recentTouchedFiles limit (path: Message list) =
        path
        |> List.rev
        |> Seq.collect (fun message ->
            match message.body with
            | MessageBody.Assistant turn -> List.rev turn.calls
            | _ -> [])
        |> Seq.choose (fun call ->
            match call.name with
            | "read"
            | "edit"
            | "write" ->
                ToolArguments.parse call.name (fun root -> Ok(ToolArguments.text root "path")) call.arguments
                |> Result.toOption
                |> Option.flatten
                |> Option.filter (String.IsNullOrWhiteSpace >> not)
            | _ -> None)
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

    let budgetSpent (session: Session) =
        session.budget
        |> Option.exists (fun budget -> Usage.spent session.spent >= budget)

    let isConcurrencySafe (kind: ToolKind) : bool =
        match kind with
        | ToolKind.Read
        | ToolKind.Agent
        | ToolKind.Harness -> true
        | ToolKind.Edit
        | ToolKind.Execute
        | ToolKind.Sandboxed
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

    /// A classifier verdict as a permission decision. A block or a failure opens a prompt.
    let classified (verdict: Result<Verdict * Usage, string>) =
        match verdict with
        | Ok(Verdict.Allow, usage) -> Decision.Allow, Some usage
        | Ok(Verdict.Block _, usage) -> Decision.Ask, Some usage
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

    /// A finished child Session's answer, from the last message of its path.
    let childOutcome (last: MessageBody option) =
        match last with
        | Some(MessageBody.Assistant turn) -> Outcome.Returned [ Part.Text(textOf turn.parts) ]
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

        ToolArguments.parse "ask_user" decode arguments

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
                        Part.Saved(FileRef relative, text.Substring(0, min 2_000 text.Length)), Some(relative, text)
                    | other -> other, None)

            Outcome.Returned(List.map fst folded), List.choose snd folded
        | other -> other, []

    /// Tools offered to a Session: selected adapters and built-ins, without `agent` at the depth limit.
    let offered maxDepth depth (builtins: ToolSpec list) (adapters: ToolSpec list) (settings: Settings) =
        adapters @ builtins
        |> List.filter (fun spec -> settings.tools.Contains spec.name)
        |> List.filter (fun spec -> spec.name <> "agent" || depth < maxDepth)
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
            |> List.exists (fun task -> task.state = TaskState.Running || task.state = TaskState.Pending)

        if session.closed then
            SessionState.Closed
        elif not waiting.IsEmpty then
            SessionState.WaitingForUser waiting
        elif active || stepping then
            SessionState.Running
        else
            SessionState.Idle

    /// Unfinished tasks keep a Session busy.
    let unfinished (tasks: TaskRecord list) =
        tasks
        |> List.exists (fun task ->
            match task.state with
            | TaskState.Done _ -> false
            | TaskState.Pending
            | TaskState.WaitingForPermission _
            | TaskState.WaitingForAnswer
            | TaskState.Running -> true)
