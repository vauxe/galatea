namespace Galatea.Agent

open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Text.Json

module internal SessionHistory =
    let private snippetChars = 240
    let descendantLimit = 100

    type ListOptions =
        { query: string option
          workdir: string option
          includeClosed: bool
          rootsOnly: bool
          since: DateTimeOffset option
          until: DateTimeOffset option
          limit: int }

    type SearchOptions =
        { query: string
          workdir: string option
          includeClosed: bool
          rootsOnly: bool
          since: DateTimeOffset option
          until: DateTimeOffset option
          kinds: MessageKind list option
          errorsOnly: bool
          limit: int }

    type MessageFilters =
        { query: string option
          kinds: MessageKind list option
          errorsOnly: bool
          since: DateTimeOffset option
          until: DateTimeOffset option }

    [<RequireQualifiedAccess>]
    type ReadSelection =
        | Around of MessageId * radius: int
        | Filtered of MessageFilters

    type ReadOptions =
        { target: SessionId
          selection: ReadSelection
          compact: bool
          activeBranchOnly: bool
          offset: int64
          limit: int }

    let anchor options =
        match options.selection with
        | ReadSelection.Around(id, radius) -> Some(id, radius)
        | ReadSelection.Filtered _ -> None

    [<RequireQualifiedAccess>]
    type Request =
        | List of ListOptions
        | Search of SearchOptions
        | Inspect of SessionId
        | Read of ReadOptions

    let spec =
        { name = BuiltInTool.SessionHistory
          description =
            "List Sessions by activity, search literal message text by kind, error or time, inspect descendant Sessions and tasks, or read a compact or full transcript. Read a search hit by session_id and message_id with optional around context. Read pages use 1-based line offsets."
          schema =
            """{"type":"object","properties":{"action":{"type":"string","enum":["list","search","inspect","read"]},"session_id":{"type":"string"},"message_id":{"type":"string"},"query":{"type":"string"},"workdir":{"type":"string"},"include_closed":{"type":"boolean"},"roots_only":{"type":"boolean"},"kinds":{"type":"array","minItems":1,"uniqueItems":true,"items":{"type":"string","enum":KINDS}},"errors_only":{"type":"boolean"},"since":{"type":"string","format":"date-time"},"until":{"type":"string","format":"date-time"},"around":{"type":"integer","minimum":0,"maximum":50},"compact":{"type":"boolean"},"active_branch_only":{"type":"boolean"},"offset":{"type":"integer","minimum":1},"limit":{"type":"integer","minimum":1}},"required":["action"],"additionalProperties":false}"""
                .Replace("KINDS", Json.write MessageKind.names) }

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

    type private Validation() =
        member _.Bind(value, next) = Result.bind next value
        member _.Return value = Ok value
        member _.ReturnFrom value = value

    let private validate = Validation()

    let private timestamp (value: JsonElement) =
        match ToolArguments.tryText value with
        | Some text when
            text.EndsWith('Z')
            || (text.Length >= 6 && (text[text.Length - 6] = '+' || text[text.Length - 6] = '-'))
            ->
            match value.TryGetDateTimeOffset() with
            | true, at -> Some at
            | _ -> None
        | _ -> None

    let private kindArray (value: JsonElement) =
        if value.ValueKind <> JsonValueKind.Array then
            None
        else
            let values =
                value.EnumerateArray()
                |> Seq.choose (ToolArguments.tryText >> Option.bind MessageKind.parse)
                |> List.ofSeq

            if
                not values.IsEmpty
                && values.Length = value.GetArrayLength()
                && List.distinct values = values
            then
                Some values
            else
                None

    let private radius (value: JsonElement) =
        if value.ValueKind = JsonValueKind.Number then
            match value.TryGetInt32() with
            | true, n when n >= 0 && n <= 50 -> Some n
            | _ -> None
        else
            None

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

            let flag name fallback =
                optional root name boolean "a boolean"
                |> Result.map (Option.defaultValue fallback)

            let dates () =
                validate {
                    let! since = optional root "since" timestamp "an ISO-8601 timestamp with an offset"
                    let! until = optional root "until" timestamp "an ISO-8601 timestamp with an offset"

                    match since, until with
                    | Some first, Some last when first > last ->
                        return! Error "session_history 'since' must be at or before 'until'."
                    | _ -> return since, until
                }

            let messageKinds () =
                optional root "kinds" kindArray "a nonempty array of unique supported kinds"

            let number name defaultValue map =
                optional root name positive "a positive integer"
                |> Result.map (Option.defaultValue defaultValue >> map)

            let limit defaultValue maximum =
                number "limit" defaultValue (min maximum >> int)

            let scoped =
                [ "query"
                  "workdir"
                  "include_closed"
                  "roots_only"
                  "limit"
                  "since"
                  "until" ]

            let filters = [ "kinds"; "errors_only" ]

            match ToolArguments.text root "action" with
            | Some "list" ->
                validate {
                    do! fields root "list" scoped
                    let! query = query ()
                    let! workdir = workdir ()
                    let! includeClosed = flag "include_closed" true
                    let! rootsOnly = flag "roots_only" false
                    let! since, until = dates ()
                    let! limit = limit 20L 100L

                    return
                        Request.List
                            { query = query
                              workdir = workdir
                              includeClosed = includeClosed
                              rootsOnly = rootsOnly
                              since = since
                              until = until
                              limit = limit }
                }
            | Some "search" ->
                validate {
                    do! fields root "search" (scoped @ filters)

                    let! query =
                        nonblankText "query"
                        |> Result.bind (function
                            | Some q -> Ok q
                            | None -> Error "session_history 'search' requires a nonblank string 'query'.")

                    let! workdir = workdir ()
                    let! includeClosed = flag "include_closed" true
                    let! rootsOnly = flag "roots_only" false
                    let! kinds = messageKinds ()
                    let! errorsOnly = flag "errors_only" false
                    let! since, until = dates ()
                    let! limit = limit 20L 50L

                    return
                        Request.Search
                            { query = query
                              workdir = workdir
                              includeClosed = includeClosed
                              rootsOnly = rootsOnly
                              kinds = kinds
                              errorsOnly = errorsOnly
                              since = since
                              until = until
                              limit = limit }
                }
            | Some "inspect" ->
                fields root "inspect" [ "session_id" ]
                |> Result.bind target
                |> Result.map Request.Inspect
            | Some "read" ->
                validate {
                    let selection = "query" :: "since" :: "until" :: filters

                    do!
                        fields
                            root
                            "read"
                            (selection
                             @ [ "session_id"
                                 "message_id"
                                 "around"
                                 "compact"
                                 "active_branch_only"
                                 "offset"
                                 "limit" ])

                    let! target = target ()
                    let! message = nonblankText "message_id"
                    let! around = optional root "around" radius "an integer between 0 and 50"
                    let! compact = flag "compact" false
                    let! activeBranchOnly = flag "active_branch_only" false
                    let! query = query ()
                    let! kinds = messageKinds ()
                    let! errorsOnly = flag "errors_only" false
                    let! since, until = dates ()
                    let! offset = number "offset" 1L id

                    let! limit =
                        if compact then
                            limit (int64 Int32.MaxValue) (int64 Int32.MaxValue)
                        else
                            limit 200L 500L

                    if around.IsSome && message.IsNone then
                        return! Error "session_history 'around' requires 'message_id'."
                    elif
                        message.IsSome
                        && List.exists (fun (name: string) -> fst (root.TryGetProperty name)) selection
                    then
                        return!
                            Error
                                "session_history 'message_id' cannot be combined with 'query', 'kinds', 'errors_only', 'since' or 'until'."
                    else
                        let selected =
                            match message with
                            | Some id -> ReadSelection.Around(MessageId id, defaultArg around 0)
                            | None ->
                                ReadSelection.Filtered
                                    { query = query
                                      kinds = kinds
                                      errorsOnly = errorsOnly
                                      since = since
                                      until = until }

                        return
                            Request.Read
                                { target = target
                                  selection = selected
                                  compact = compact
                                  activeBranchOnly = activeBranchOnly
                                  offset = offset
                                  limit = limit }
                }
            | _ -> Error "session_history requires 'action' to be 'list', 'search', 'inspect', or 'read'."

        ToolArguments.parse spec.name decode arguments

    let private sessionId (SessionId id) = id

    let private truncate limit (suffix: string) (text: string) =
        if limit <= 0 then
            ""
        elif text.Length <= limit then
            text
        elif limit <= suffix.Length then
            TextBoundary.prefix limit text
        else
            TextBoundary.prefix (limit - suffix.Length) text + suffix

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
        let text = Transcript.formatBody message.body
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
                |> TextBoundary.beforeSurrogatePair text

            let finish = TextBoundary.beforeSurrogatePair text (start + width)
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
                                | Part.Image _
                                | Part.Diff _ -> None)
                            |> String.concat ""

                        if
                            options.query
                            |> Option.forall (fun query ->
                                [ id; defaultArg session.title ""; session.settings.directory; preview ]
                                |> List.exists (matches query))
                        then
                            yield summary, preview
            }
            |> Seq.truncate (options.limit + 1)
            |> List.ofSeq

        if entries.IsEmpty then
            truncate maxChars "…" "No Sessions matched."
        else
            let hasMore = entries.Length > options.limit

            let footer =
                if hasMore then
                    "(More Sessions matched. Increase the limit or refine the filters.)"
                else
                    "(Session list truncated to character limit.)"

            entries
            |> Seq.truncate options.limit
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
            |> boundedEntries maxChars footer hasMore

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
        | TaskState.Approved -> "Approved"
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
        (children: (int * Session * SessionState) seq)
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

            for index, (depth, child, state) in children |> Seq.truncate (descendantLimit + 1) |> Seq.indexed do
                if index = 0 then
                    yield "Child Sessions:"

                if index = descendantLimit then
                    yield $"  (More descendants omitted after %d{descendantLimit}.)"
                else
                    let indent = String(' ', 2 * depth)

                    yield
                        $"%s{indent}session_id=%s{sessionId child.id} state=%s{stateText state} %s{spend child} title=%s{title child}"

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

    let formatRead (maxChars: int) (options: ReadOptions) (messages: Message list) =
        let maxChars = max 0 maxChars

        let selection =
            match options.selection with
            | ReadSelection.Around(id, radius) ->
                match messages |> List.tryFindIndex (fun message -> message.id = id) with
                | Some index ->
                    let start = max 0 (index - radius)

                    Ok("", messages |> List.skip start |> List.truncate (index - start + radius + 1))
                | None -> Error "No message with that ID exists in this Session."
            | ReadSelection.Filtered filters when
                filters.query.IsSome
                || filters.kinds.IsSome
                || filters.errorsOnly
                || filters.since.IsSome
                || filters.until.IsSome
                ->
                let matching =
                    messages
                    |> List.filter (fun message ->
                        (filters.since |> Option.forall (fun at -> message.at >= at))
                        && (filters.until |> Option.forall (fun at -> message.at <= at))
                        && (filters.kinds
                            |> Option.forall (List.contains (MessageClassification.kind message.body)))
                        && (not filters.errorsOnly || MessageClassification.hasError message.body)
                        && (filters.query
                            |> Option.forall (fun query -> Transcript.formatBody message.body |> matches query)))

                Ok($"Showing %d{matching.Length} matching messages of %d{messages.Length}:\n", matching)
            | ReadSelection.Filtered _ -> Ok("", messages)

        selection
        |> Result.map (fun (header, selected) ->
            if selected.IsEmpty then
                header + "No messages to show."
            else
                let lines =
                    (Transcript.formatMessages options.compact (anchor options |> Option.map fst) selected).Split '\n'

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
