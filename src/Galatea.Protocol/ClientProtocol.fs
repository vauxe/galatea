namespace Galatea.Protocol

open System
open System.Text
open System.Text.Json
open System.Text.Json.Nodes

/// Client encoding and notification decoding for the shared HTTP protocol.
module ClientProtocol =
    let encode request =
        match request with
        | Request.Execute(id, operation, body) ->
            let kind, field, name = RequestOperation.wire operation
            let root = JsonObject()

            for property in body.EnumerateObject() do
                if property.Name <> "kind" && property.Name <> "id" && Some property.Name <> field then
                    root.Add(property.Name, JsonNode.Parse(property.Value.GetRawText()))

            root.Add("kind", JsonValue.Create kind)
            root.Add("id", JsonValue.Create id)
            field |> Option.iter (fun field -> root.Add(field, JsonValue.Create name))
            root.ToJsonString()
        | Request.ReadHistory(id, request) -> (HistoryRead.toJson id request).GetRawText()
        | Request.Control(id, request) -> (ControlRequest.toJson id request).GetRawText()
        | Request.Rename(id, request) ->
            JsonSerializer.Serialize
                {| kind = "rename"
                   id = id
                   session_id = request.session_id
                   title = request.title |}
        | Request.Sessions(id, query) -> (SessionsQuery.toJson id query).GetRawText()
        | Request.Message message ->
            let root =
                (JsonSerializer.SerializeToNode(message) |> Option.ofObj |> Option.get).AsObject()

            root.Add("kind", JsonValue.Create "message")

            if message.workdir.IsNone then
                root.Remove "workdir" |> ignore

            if message.session.IsNone then
                root.Remove "session" |> ignore

            if message.session_id.IsNone then
                root.Remove "session_id" |> ignore

            if message.model.IsNone then
                root.Remove "model" |> ignore

            if message.reasoning_effort.IsNone then
                root.Remove "reasoning_effort" |> ignore

            if message.capture.IsNone then
                root.Remove "capture" |> ignore

            root.ToJsonString()

    let decode maximumBytes (line: string) =
        try
            if UTF8Encoding(false, true).GetByteCount line > maximumBytes then
                invalidOp "Notification exceeds its byte limit."

            use document = JsonDocument.Parse line
            let root = document.RootElement

            if root.ValueKind <> JsonValueKind.Object then
                invalidOp "A notification must be an object."

            let names = root.EnumerateObject() |> Seq.map _.Name |> Seq.toList

            if (Set.ofList names).Count <> names.Length then
                invalidOp "Duplicate notification property."

            let text name =
                let value = root.GetProperty(name: string)

                if value.ValueKind <> JsonValueKind.String then
                    invalidOp (name + " must be text.")

                value.GetString()
                |> Option.ofObj
                |> Option.defaultWith (fun () -> invalidOp (name + " is required."))

            let optional name =
                match root.TryGetProperty(name: string) with
                | false, _ -> None
                | true, value when value.ValueKind = JsonValueKind.Null -> None
                | _ -> Some(text name)

            let sequence () = root.GetProperty("sequence").GetInt64()
            let session () = text "session"

            match text "kind" with
            | "accepted" -> Notification.Accepted(text "id", session (), text "input", sequence ())
            | "session" -> Notification.Session(root.Deserialize<SessionSnapshot>() |> Option.ofObj |> Option.get)
            | "call" -> Notification.Call(root.Deserialize<CallSnapshot>() |> Option.ofObj |> Option.get)
            | "control" -> Notification.Control(session (), text "input", sequence (), text "text")
            | "reply" ->
                Notification.Reply(
                    session (),
                    text "call",
                    sequence (),
                    text "text",
                    optional "turn",
                    optional "attempt"
                )
            | "goal" ->
                Notification.Goal(
                    session (),
                    sequence (),
                    root.Deserialize<GoalSnapshot>() |> Option.ofObj |> Option.get
                )
            | "delta" ->
                let kind = text "content_kind"

                if kind <> "text" && kind <> "reasoning" then
                    invalidOp "Unknown delta content kind."

                Notification.Delta(session (), text "turn", text "attempt", (kind = "reasoning"), text "text")
            | "problem" ->
                Notification.Problem
                    { id = optional "id"
                      text = text "text" }
            | "history_limit" ->
                let value = root.GetProperty "retained_bytes"

                if value.ValueKind = JsonValueKind.Null then
                    Notification.HistoryLimit None
                else
                    let count = value.GetInt64()

                    if count < 0L then
                        invalidOp "retained_bytes must be nonnegative."

                    Notification.HistoryLimit(Some count)
            | "sessions"
            | "recall"
            | "workspace"
            | "settings" as kind -> Notification.Query(kind, text "id", root.GetProperty("items").Clone())
            | "renamed" as kind -> Notification.Query(kind, text "id", root.GetProperty("items").Clone())
            | _ -> invalidOp "Unknown notification kind."
            |> Ok
        with
        | :? JsonException as error -> Error error.Message
        | :? InvalidOperationException as error -> Error error.Message
        | :? Collections.Generic.KeyNotFoundException -> Error "A notification property is missing."
        | :? EncoderFallbackException -> Error "Notification is not valid UTF-8 text."
        | :? FormatException -> Error "Invalid notification number."
