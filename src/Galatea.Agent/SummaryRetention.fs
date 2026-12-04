namespace Galatea.Agent

open System.Collections.Generic
open System.Threading

module internal SummaryRetention =
    let private retainedParts parts =
        parts
        |> List.choose (function
            | Part.Text text -> Some text
            | Part.TodoList items -> Some(TodoItem.confirmation items)
            | Part.Image(FileRef path, media) -> Some $"[Image %s{media}: %s{path}]"
            | Part.Saved(FileRef path, preview) -> Some $"[Saved text: %s{path}] %s{preview}"
            | Part.Diff _ -> None)
        |> String.concat ""

    let private collect
        retainedResult
        (readPage: MessageId -> Message list)
        (head: MessageId option)
        (cancellation: CancellationToken)
        =
        let retained = ResizeArray<_>()
        let seen = HashSet<string>()
        let mutable results = []
        let mutable exchange = []
        let mutable finalTurn = false
        let mutable hasUser = false
        let mutable foundExchange = false
        let mutable next = head

        while next.IsSome do
            cancellation.ThrowIfCancellationRequested()
            let page = readPage next.Value

            for message in page do
                match message.body with
                | MessageBody.Result(call, TaskReply.Finished(Outcome.Returned parts)) ->
                    results <- (call, parts) :: results
                | MessageBody.Assistant turn ->
                    if not results.IsEmpty then
                        let named =
                            turn.calls
                            |> List.choose (fun call -> retainedResult call |> Option.map (fun name -> call.id, name))
                            |> Map.ofList

                        for call, parts in List.rev results do
                            match Map.tryFind call named with
                            | Some name when seen.Add name -> retained.Add(name, call, parts)
                            | _ -> ()

                        results <- []

                    if not foundExchange then
                        if hasUser then
                            foundExchange <- true
                        elif finalTurn || AssistantTurn.completion turn = TurnCompletion.Natural then
                            finalTurn <- true
                            let text = retainedParts turn.parts

                            if text <> "" then
                                exchange <- ("Assistant: ", text) :: exchange
                | MessageBody.Input(Source.User, parts) when finalTurn && not foundExchange ->
                    hasUser <- true
                    exchange <- ("User: ", retainedParts parts) :: exchange
                | _ -> ()

            next <- page |> List.tryLast |> Option.bind _.parent

        (if hasUser then exchange else []), List.ofSeq retained

    let compose retainedResult heading readPage head summary todos capacity cancellation =
        let checklist =
            match todos with
            | None -> ""
            | Some items ->
                let json =
                    items
                    |> List.map (fun (item: TodoItem) ->
                        {|
                            title = item.title
                            status = TodoStatus.key item.status
                        |})
                    |> Json.write

                "\n\nCurrent todo list:\n" + json

        let exchange, retained = collect retainedResult readPage head cancellation

        let history =
            "\n\nQuery earlier messages with session_query SQL, including rows before this summary."

        let entries =
            [
                match exchange with
                | [] -> ()
                | passages ->
                    yield "\n\nNewest completed exchange:", "", ""

                    for role, text in passages do
                        yield "\n" + role, text, "[Passage omitted. Query messages with session_query.]"

                if not retained.IsEmpty then
                    yield "\n\n" + heading, "", ""

                for name, call, parts in retained do
                    let saved =
                        parts
                        |> List.tryPick (function
                            | Part.Saved(FileRef path, _) -> Some path
                            | _ -> None)

                    let pointer =
                        match saved with
                        | Some path -> $"Saved at %s{path}"
                        | None ->
                            let literal = call.Replace("'", "''")
                            $"Use session_query on the active branch from sessions.head_id through messages.parent_id. Filter result rows by json_extract(m.body, '%s{StorePath.resultCallId}') = '%s{literal}'."

                    let content =
                        parts
                        |> List.choose (function
                            | Part.Text text -> Some text
                            | Part.Saved(FileRef path, _) -> Some("Saved at " + path)
                            | _ -> None)
                        |> String.concat "\n"

                    yield "\n" + name + ": ", content, pointer
            ]

        let minimum =
            entries
            |> List.sumBy (fun (label, content, pointer) ->
                int64 label.Length + int64 (min content.Length pointer.Length))

        let available = capacity - int64 history.Length - int64 checklist.Length - minimum

        if available < int64 (String.length summary) then
            Error "The summary and its history lookup hints exceed the remaining context window."
        else
            let mutable remaining = available - int64 summary.Length

            let retained =
                [
                    for label, content, pointer in entries do
                        let extra = max 0L (int64 content.Length - int64 pointer.Length)

                        if extra <= remaining then
                            remaining <- remaining - extra
                            yield label + content
                        else
                            yield label + pointer
                ]

            Ok(summary + checklist + String.concat "" retained + history)
