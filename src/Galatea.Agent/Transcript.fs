namespace Galatea.Agent

open System

module Transcript =
    let private part =
        function
        | Part.Text text -> text
        | Part.TodoList items -> TodoItem.confirmation items
        | Part.Diff _ -> ""
        | Part.Saved(FileRef path, preview) -> $"[saved: %s{path}]\n%s{preview}"
        | Part.Image(FileRef path, mediaType) -> $"[image: %s{path} (%s{mediaType})]"

    let private lines body =
        let parts values =
            values |> List.map part |> List.filter (String.IsNullOrEmpty >> not)

        match body with
        | MessageBody.Input(_, values) -> parts values
        | MessageBody.Assistant turn ->
            parts turn.parts
            @ [
                for call in turn.calls -> $"[tool_call %s{call.id}: %s{call.name} %s{call.arguments}]"
            ]
        | MessageBody.Result(callId, reply) ->
            $"[tool_result %s{callId}]"
            :: (match reply with
                | TaskReply.Started(TaskId id, FileRef path) -> [ $"[started %s{id}: %s{path}]" ]
                | TaskReply.Finished outcome ->
                    match outcome with
                    | Outcome.Returned values -> parts values
                    | Outcome.Failed text -> [ "[failed]"; text ]
                    | Outcome.Denied text -> [ "[denied]"; text ]
                    | Outcome.Cancelled -> [ "[cancelled]" ]
                    | Outcome.Unknown text -> [ "[unknown]"; text ])
        | MessageBody.Summary text -> [ "[summary]"; text ]
        | MessageBody.Notice text -> [ "[notice]"; text ]

    let formatBody body = lines body |> String.concat "\n"

    let private role =
        function
        | MessageBody.Input(Source.User, _) -> "user"
        | MessageBody.Input(Source.Peer(PeerOrigin.Session(SessionId id)), _) -> "session:" + id
        | MessageBody.Input(Source.Peer(PeerOrigin.Group(GroupId id)), _) -> "group:" + id
        | MessageBody.Input(Source.Task(TaskId id), _) -> "task:" + id
        | MessageBody.Input(Source.System name, _) -> "system:" + name
        | MessageBody.Assistant _ -> "assistant"
        | MessageBody.Result _ -> "tool"
        | MessageBody.Summary _ -> "summary"
        | MessageBody.Notice _ -> "notice"

    let formatMessages (messages: Message list) =
        messages
        |> List.mapi (fun index message ->
            let (MessageId messageId) = message.id
            let timestamp = message.at.ToString("O")

            let header =
                $"### [%d{index + 1}] %s{role message.body} (%s{messageId}, %s{timestamp})"

            String.concat "\n" (header :: lines message.body))
        |> String.concat "\n\n"
