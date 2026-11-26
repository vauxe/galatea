namespace Galatea.Agent

open System

module Transcript =
    let private part =
        function
        | Part.Text text -> text
        | Part.Diff _ -> ""
        | Part.Saved(FileRef path, preview) -> $"[saved: %s{path}]\n%s{preview}"
        | Part.Image(FileRef path, mediaType) -> $"[image: %s{path} (%s{mediaType})]"

    let private lines preview body =
        let parts values =
            values
            |> List.map part
            |> List.filter (String.IsNullOrEmpty >> not)
            |> List.map preview

        match body with
        | MessageBody.Input(_, values) -> parts values
        | MessageBody.Assistant turn ->
            parts turn.parts
            @ [ for call in turn.calls -> $"[tool_call %s{call.id}: %s{call.name} %s{preview call.arguments}]" ]
        | MessageBody.Result(callId, reply) ->
            $"[tool_result %s{callId}]"
            :: (match reply with
                | TaskReply.Started(TaskId id, FileRef path) -> [ preview $"[started %s{id}: %s{path}]" ]
                | TaskReply.Finished outcome ->
                    match outcome with
                    | Outcome.Returned values -> parts values
                    | Outcome.Failed text -> [ "[failed]"; preview text ]
                    | Outcome.Denied text -> [ "[denied]"; preview text ]
                    | Outcome.Cancelled -> [ "[cancelled]" ]
                    | Outcome.Unknown text -> [ "[unknown]"; preview text ])
        | MessageBody.Summary text -> [ "[summary]"; preview text ]
        | MessageBody.Notice text -> [ "[notice]"; preview text ]

    let formatBody body = lines id body |> String.concat "\n"

    let private role =
        function
        | MessageBody.Input(Source.User, _) -> "user"
        | MessageBody.Input(Source.Agent(SessionId id), _) -> "agent:" + id
        | MessageBody.Input(Source.Task(TaskId id), _) -> "task:" + id
        | MessageBody.Input(Source.Harness name, _) -> "harness:" + name
        | MessageBody.Assistant _ -> "assistant"
        | MessageBody.Result _ -> "tool"
        | MessageBody.Summary _ -> "summary"
        | MessageBody.Notice _ -> "notice"

    let private preview id (text: string) =
        let line (value: string) =
            value.ReplaceLineEndings(" ").Replace('\t', ' ')

        if text.Length <= 240 then
            line text
        else
            let keep = TextBoundary.beforeSurrogatePair text 240
            $"%s{line (text.Substring(0, keep))}… [%d{text.Length - keep} chars omitted; read message_id=%s{id} for full content]"

    let formatMessages compact anchor (messages: Message list) =
        messages
        |> List.mapi (fun index message ->
            let (MessageId messageId) = message.id
            let timestamp = message.at.ToString("O")
            let marker = if Some message.id = anchor then " (anchor)" else ""

            let header =
                $"### [%d{index + 1}] %s{role message.body} (%s{messageId}, %s{timestamp})%s{marker}"

            let render = if compact then preview messageId else id
            String.concat "\n" (header :: lines render message.body))
        |> String.concat "\n\n"
