namespace Galatea.Agent

open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Text.Json

module internal SessionHistory =
    let private snippetChars = 240

    type ListOptions =
        { query: string option
          workdir: string option
          includeClosed: bool
          limit: int }

    type SearchOptions =
        { query: string
          workdir: string option
          includeClosed: bool
          limit: int }

    type ReadOptions =
        { target: SessionId
          message: MessageId option
          query: string option
          offset: int64
          limit: int }

    [<RequireQualifiedAccess>]
    type Request =
        | List of ListOptions
        | Search of SearchOptions
        | Inspect of SessionId
        | Read of ReadOptions

    let spec =
        { name = "session_history"
          description =
            "Use list to find Sessions, search to find stored messages across Sessions, inspect for Session state and tasks, or read for stored messages with bounded 1-based line pagination. Search returns session_id and message_id for exact reads."
          schema =
            """{"type":"object","properties":{"action":{"type":"string","enum":["list","search","inspect","read"]},"session_id":{"type":"string"},"message_id":{"type":"string"},"query":{"type":"string"},"workdir":{"type":"string"},"include_closed":{"type":"boolean"},"offset":{"type":"integer","minimum":1},"limit":{"type":"integer","minimum":1}},"required":["action"],"additionalProperties":false}""" }

    let private nonblank (value: string) = not (String.IsNullOrWhiteSpace value)

    let private optional (root: JsonElement) name decode requirement =
        match root.TryGetProperty(name: string) with
        | false, _ -> Ok None
        | true, value ->
            match decode value with
            | Some parsed -> Ok(Some parsed)
            | None -> Error $"session_history '%s{name}' must be %s{requirement}."

    let private positive (value: JsonElement) =
        if value.ValueKind = JsonValueKind.Number then
            match value.TryGetInt64() with
            | true, number when number >= 1L -> Some number
            | _ -> None
        else
            None

    let private boolean (value: JsonElement) =
        match value.ValueKind with
        | JsonValueKind.True -> Some true
        | JsonValueKind.False -> Some false
        | _ -> None

    let private fields (root: JsonElement) action allowed =
        root.EnumerateObject()
        |> Seq.countBy _.Name
        |> Seq.tryPick (fun (name, count) ->
            if count > 1 then
                Some $"session_history received '%s{name}' more than once."
            elif name <> "action" && not (List.contains name allowed) then
                Some $"session_history '%s{action}' does not accept '%s{name}'."
            else
                None)
        |> function
            | Some reason -> Error reason
            | None -> Ok()

    let private resolveWorkdir (directory: string) (workdir: string option) =
        match workdir with
        | None -> Ok None
        | Some path ->
            try
                Ok(Some(Path.GetFullPath(path, Path.GetFullPath directory)))
            with
            | :? ArgumentException
            | :? NotSupportedException
            | :? PathTooLongException -> Error "session_history 'workdir' must be a valid path."

    let parse (current: Session) arguments =
        let decode root =
            let nonblankText name =
                optional root name (ToolArguments.tryText >> Option.filter nonblank) "a nonblank string"

            let target () =
                nonblankText "session_id"
                |> Result.map (Option.map SessionId >> Option.defaultValue current.id)

            let query () =
                optional root "query" ToolArguments.tryText "a string"
                |> Result.map (Option.filter nonblank)

            let workdir () =
                nonblankText "workdir"
                |> Result.bind (resolveWorkdir current.settings.directory)

            let includeClosed () =
                optional root "include_closed" boolean "a boolean"
                |> Result.map (Option.defaultValue true)

            let number name defaultValue map =
                optional root name positive "a positive integer"
                |> Result.map (Option.defaultValue defaultValue >> map)

            let limit defaultValue maximum =
                number "limit" defaultValue (min maximum >> int)

            match ToolArguments.text root "action" with
            | Some "list" ->
                fields root "list" [ "query"; "workdir"; "include_closed"; "limit" ]
                |> Result.bind (fun () ->
                    match query (), workdir (), includeClosed (), limit 20L 100L with
                    | Ok query, Ok workdir, Ok includeClosed, Ok limit ->
                        Ok(
                            Request.List
                                { query = query
                                  workdir = workdir
                                  includeClosed = includeClosed
                                  limit = limit }
                        )
                    | Error reason, _, _, _
                    | _, Error reason, _, _
                    | _, _, Error reason, _
                    | _, _, _, Error reason -> Error reason)
            | Some "search" ->
                fields root "search" [ "query"; "workdir"; "include_closed"; "limit" ]
                |> Result.bind (fun () ->
                    match nonblankText "query", workdir (), includeClosed (), limit 20L 50L with
                    | Ok(Some query), Ok workdir, Ok includeClosed, Ok limit ->
                        Ok(
                            Request.Search
                                { query = query
                                  workdir = workdir
                                  includeClosed = includeClosed
                                  limit = limit }
                        )
                    | Ok None, _, _, _ -> Error "session_history 'search' requires a nonblank string 'query'."
                    | Error reason, _, _, _
                    | _, Error reason, _, _
                    | _, _, Error reason, _
                    | _, _, _, Error reason -> Error reason)
            | Some "inspect" ->
                fields root "inspect" [ "session_id" ]
                |> Result.bind target
                |> Result.map Request.Inspect
            | Some "read" ->
                fields root "read" [ "session_id"; "message_id"; "query"; "offset"; "limit" ]
                |> Result.bind (fun () ->
                    match target (), nonblankText "message_id", query (), number "offset" 1L id, limit 200L 500L with
                    | Ok target, Ok message, Ok query, Ok offset, Ok limit ->
                        Ok(
                            Request.Read
                                { target = target
                                  message = Option.map MessageId message
                                  query = query
                                  offset = offset
                                  limit = limit }
                        )
                    | Error reason, _, _, _, _
                    | _, Error reason, _, _, _
                    | _, _, Error reason, _, _
                    | _, _, _, Error reason, _
                    | _, _, _, _, Error reason -> Error reason)
            | _ -> Error "session_history requires 'action' to be 'list', 'search', 'inspect', or 'read'."

        ToolArguments.parse spec.name decode arguments

    let private sessionId (SessionId id) = id

    let private beforeSurrogatePair (text: string) index =
        if index > 0 && index < text.Length && Char.IsSurrogatePair(text, index - 1) then
            index - 1
        else
            index

    let private truncate limit (suffix: string) (text: string) =
        if limit <= 0 then
            ""
        elif text.Length <= limit then
            text
        elif limit <= suffix.Length then
            text.Substring(0, beforeSurrogatePair text limit)
        else
            let length = beforeSurrogatePair text (limit - suffix.Length)
            text.Substring(0, length) + suffix

    let private flattenLine (text: string) =
        text.ReplaceLineEndings(" ").Replace('\t', ' ')

    let private oneLine limit text =
        text |> flattenLine |> truncate limit "…"

    let private appendLine (output: StringBuilder) (line: string) =
        if output.Length > 0 then
            output.Append('\n') |> ignore

        output.Append(line) |> ignore

    let private boundedEntries maxChars (footer: string) hasMore (entries: string seq) =
        let maxChars = max 0 maxChars
        use remaining = entries.GetEnumerator()
        let output = StringBuilder()
        let starts = Stack<int>()
        let mutable truncated = false

        while not truncated && remaining.MoveNext() do
            let entry = remaining.Current
            let separator = if output.Length = 0 then 0 else 1

            if entry.Length <= maxChars - output.Length - separator then
                starts.Push output.Length
                appendLine output entry
            else
                truncated <- true

        if hasMore || truncated then
            while starts.Count > 0 && footer.Length > maxChars - output.Length - 1 do
                output.Length <- starts.Pop()

            let available =
                if output.Length = 0 then
                    maxChars
                else
                    maxChars - output.Length - 1

            appendLine output (truncate available "…" footer)

        output.ToString()

    let boundOutcome (maxChars: int) outcome =
        let bound = truncate maxChars "…"

        match outcome with
        | Outcome.Returned parts ->
            let mutable remaining = maxChars

            parts
            |> List.choose (function
                | Part.Text text when remaining > 0 ->
                    let text = truncate remaining "…" text
                    remaining <- remaining - text.Length
                    Some(Part.Text text)
                | Part.Text _ -> None
                | part -> Some part)
            |> Outcome.Returned
        | Outcome.Failed reason -> Outcome.Failed(bound reason)
        | Outcome.Denied reason -> Outcome.Denied(bound reason)
        | Outcome.Unknown reason -> Outcome.Unknown(bound reason)
        | Outcome.Cancelled -> Outcome.Cancelled

    let private matches (query: string) (text: string) =
        text.Contains(query, StringComparison.OrdinalIgnoreCase)

    let tryMatchMessage (query: string) (message: Message) : string option =
        let text = Loop.formatTranscript [ message ]
        let index = text.IndexOf(query, StringComparison.OrdinalIgnoreCase)

        if index < 0 then
            None
        elif text.Length <= snippetChars then
            Some(flattenLine text)
        else
            let width = snippetChars - 2
            let midpoint = index + query.Length / 2

            let start =
                min (text.Length - width) (max 0 (midpoint - width / 2))
                |> beforeSurrogatePair text

            let finish = beforeSurrogatePair text (start + width)
            let leading = if start > 0 then "…" else ""
            let trailing = if finish < text.Length then "…" else ""
            let excerpt = text.Substring(start, finish - start) |> flattenLine
            Some(leading + excerpt + trailing)

    let private stateText =
        function
        | SessionState.Idle -> "Idle"
        | SessionState.Running -> "Running"
        | SessionState.WaitingForUser _ -> "WaitingForUser"
        | SessionState.Closed -> "Closed"

    let private title (session: Session) =
        defaultArg session.title "(untitled)" |> oneLine 140

    let formatSearch (maxChars: int) (current: SessionId) (hits: (Session * Message * string) list) (hasMore: bool) =
        let maxChars = max 0 maxChars

        if hits.IsEmpty then
            truncate maxChars "…" "No matching messages found."
        else
            let footer =
                "(More matches exist. Narrow query or workdir, or use action \"read\" with session_id and message_id for full content.)"

            hits
            |> Seq.map (fun (session, message, snippet) ->
                let currentLabel = if session.id = current then " (current)" else ""
                let (MessageId id) = message.id
                let timestamp = message.at.ToString("O")
                let workdirPrefix = "\n  workdir="
                let matchLine = "\n  match=" + oneLine snippetChars snippet

                let fieldsBudget =
                    max 2 (maxChars - footer.Length - 1 - workdirPrefix.Length - matchLine.Length)

                let heading =
                    $"session_id=%s{sessionId session.id}%s{currentLabel} message_id=%s{id} at=%s{timestamp} title=%s{title session}"
                    |> oneLine (fieldsBudget - 1)

                let directory = oneLine (fieldsBudget - heading.Length) session.settings.directory
                heading + workdirPrefix + directory + matchLine)
            |> boundedEntries maxChars footer hasMore

    let private budget (session: Session) =
        session.budget |> Option.map (sprintf " budget=%d") |> Option.defaultValue ""

    let private spend (session: Session) =
        $"spent=%d{Usage.spent session.spent}%s{budget session}"

    let formatList
        (maxChars: int)
        current
        (stepping: Set<SessionId>)
        (options: ListOptions)
        (summaries: SessionSummaryRecord list)
        =
        let entries =
            seq {
                for summary in summaries do
                    let session = summary.session

                    if
                        options.workdir
                        |> Option.forall (fun directory -> Permissions.within directory session.settings.directory)
                    then
                        let id = sessionId session.id

                        let preview =
                            summary.firstUserParts
                            |> Option.defaultValue []
                            |> List.choose (function
                                | Part.Text text
                                | Part.Saved(_, text) -> Some text
                                | Part.Image _ -> None)
                            |> String.concat ""

                        if
                            options.query
                            |> Option.forall (fun query ->
                                [ id; defaultArg session.title ""; session.settings.directory; preview ]
                                |> List.exists (matches query))
                        then
                            yield summary, preview
            }
            |> Seq.truncate options.limit
            |> List.ofSeq

        if entries.IsEmpty then
            truncate maxChars "…" "No Sessions matched."
        else
            entries
            |> Seq.map (fun (summary, preview) ->
                let session = summary.session
                let currentLabel = if session.id = current then " (current)" else ""

                let parent =
                    session.parent
                    |> Option.map (sessionId >> sprintf " parent=%s")
                    |> Option.defaultValue ""

                let state =
                    Loop.sessionState session summary.unfinishedTasks (stepping.Contains session.id)
                    |> stateText

                let timestamp = summary.lastActivityAt.ToString("O")

                String.concat
                    "\n"
                    [ $"session_id=%s{sessionId session.id}%s{currentLabel}%s{parent} state=%s{state} title=%s{title session}"
                      $"  workdir=%s{session.settings.directory} model=%s{session.settings.model} mode=%A{session.settings.mode}"
                      $"  %s{spend session} unfinished=%d{summary.unfinishedTasks.Length} last_activity=%s{timestamp}"
                      $"  preview=%s{oneLine 140 preview}" ])
            |> boundedEntries maxChars "(Session list truncated to character limit.)" false

    let recentTasks (tasks: TaskRecord list) =
        let unfinished, finished =
            tasks
            |> List.partition (fun task ->
                match task.state with
                | TaskState.Done _ -> false
                | _ -> true)

        unfinished @ (finished |> List.rev |> List.sortByDescending _.finishedAt)
        |> List.truncate 50

    let private taskState =
        function
        | TaskState.Pending -> "Pending"
        | TaskState.WaitingForPermission _ -> "WaitingForPermission"
        | TaskState.WaitingForAnswer -> "WaitingForAnswer"
        | TaskState.Running -> "Running"
        | TaskState.Done(Outcome.Returned _) -> "Returned"
        | TaskState.Done(Outcome.Failed reason) -> $"Failed (%s{oneLine 160 reason})"
        | TaskState.Done(Outcome.Denied reason) -> $"Denied (%s{oneLine 160 reason})"
        | TaskState.Done Outcome.Cancelled -> "Cancelled"
        | TaskState.Done(Outcome.Unknown reason) -> $"Unknown (%s{oneLine 160 reason})"

    let formatInspect
        (maxChars: int)
        (session: Session)
        state
        (messageCount: int64, summaryCount: int64)
        (estimated: int64)
        (window: int64)
        (children: (Session * SessionState) list)
        (tasks: (TaskRecord * string) list)
        =
        let settings = session.settings
        let usage = session.spent
        let parent = session.parent |> Option.map sessionId |> Option.defaultValue "(none)"
        let effort = defaultArg settings.effort "(default)"

        let timestamp name (at: DateTimeOffset option) =
            at
            |> Option.map (fun value ->
                let rendered = value.ToString("O")
                $" %s{name}=%s{rendered}")
            |> Option.defaultValue ""

        seq {
            yield $"session_id=%s{sessionId session.id} parent=%s{parent} root=%s{sessionId session.root}"
            yield $"title=%s{title session} state=%s{stateText state}"
            yield $"model=%s{settings.model} effort=%s{effort} mode=%A{settings.mode} directory=%s{settings.directory}"

            yield
                $"%s{spend session} input=%d{usage.input} output=%d{usage.output} cacheRead=%d{usage.cacheRead} cacheWrite=%d{usage.cacheWrite}"

            yield
                $"estimated_context=%d{estimated}/%d{window} stored_messages=%d{messageCount} compaction_summaries=%d{summaryCount}"

            if not children.IsEmpty then
                yield "Child Sessions:"

                for child, state in children do
                    yield
                        $"  session_id=%s{sessionId child.id} state=%s{stateText state} %s{spend child} title=%s{title child}"

            yield "Tasks:"

            if tasks.IsEmpty then
                yield "  (none)"

            for task, output in tasks do
                let (TaskId id) = task.id

                let times =
                    timestamp "started" task.startedAt + timestamp "finished" task.finishedAt

                yield $"  task_id=%s{id} name=%s{task.name} state=%s{taskState task.state}%s{times}"
                yield $"    arguments=%s{oneLine 160 task.arguments} output=%s{output}"
        }
        |> boundedEntries maxChars "(Session inspection truncated to character limit.)" false

    let formatRead (maxChars: int) (options: ReadOptions) (log: StoredMessage list) =
        let maxChars = max 0 maxChars
        let messages = log |> List.filter (not << _.queued) |> List.map _.message

        let selection =
            match options.message, options.query with
            | Some id, _ ->
                match messages |> List.tryFind (fun (message: Message) -> message.id = id) with
                | Some message -> Ok("", [ message ])
                | None -> Error "No message with that ID exists in this Session."
            | None, Some query ->
                let matching =
                    messages
                    |> List.filter (fun message -> Loop.formatTranscript [ message ] |> matches query)

                Ok($"Showing %d{matching.Length} matching messages of %d{messages.Length}:\n", matching)
            | None, None -> Ok("", messages)

        selection
        |> Result.map (fun (header, selected) ->
            if selected.IsEmpty then
                header + "No messages to show."
            else
                let lines = (Loop.formatTranscript selected).Split '\n'

                if options.offset > int64 lines.Length then
                    header + "No lines at that offset."
                else
                    let start = int options.offset - 1
                    let finish = start + min options.limit (lines.Length - start)
                    let output = StringBuilder(header)
                    let mutable next = start
                    let mutable adding = true

                    let continuation next =
                        if next < lines.Length then
                            $"\n(More lines follow. Continue with offset %d{next + 1}.)"
                        else
                            ""

                    while adding && next < finish do
                        let prefix =
                            if next = start then
                                $"%d{next + 1}\t"
                            else
                                $"\n%d{next + 1}\t"

                        let reserved = (continuation (next + 1)).Length
                        let available = maxChars - output.Length - prefix.Length - reserved
                        let line = lines[next]
                        let fits = line.Length <= available

                        if fits || next = start then
                            output
                                .Append(prefix)
                                .Append(truncate available "… [line truncated to character limit]" line)
                            |> ignore

                            next <- next + 1
                            adding <- fits
                        else
                            adding <- false

                    output.Append(continuation next).ToString())
        |> Result.map (truncate maxChars "…")
