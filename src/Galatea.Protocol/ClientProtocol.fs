namespace Galatea.Protocol

open System
open System.Text
open System.Text.Json
open System.Text.Json.Nodes

/// The client side of the same wire protocol used by stdio and local sockets.
module ClientProtocol =
    let encode request =
        match request with
        | Request.Control(_, body)
        | Request.Recall(_, body)
        | Request.Workspace(_, body)
        | Request.Settings(_, body) -> body.GetRawText()
        | Request.Rename(_, body) -> body.GetRawText()
        | Request.Sessions(id, query) -> (SessionsQuery.toJson id query).GetRawText()
        | Request.Initialize(id, workdir) ->
            JsonSerializer.Serialize
                {| kind = "initialize"
                   id = id
                   workdir = workdir |}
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
            | "sessions"
            | "ready"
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
