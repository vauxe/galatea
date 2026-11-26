namespace Galatea.Protocol

open System.Text.Json
open Galatea.App.Common

/// Client encoding and notification decoding for the shared client protocol.
module ClientProtocol =
    let encode request =
        match request with
        | Request.Btw(id, session, question) ->
            HostJson.serialize (
                { kind = "btw"
                  id = id
                  session_id = session
                  question = question }
                : RequestWire.Btw
            )
        | Request.Answer(id, session, question, answer) ->
            HostJson.serialize (
                { kind = "answer"
                  id = id
                  session_id = session
                  question_id = question
                  text = answer }
                : RequestWire.Answer
            )
        | Request.Subscribe(id, session) ->
            HostJson.serialize (
                { kind = "subscribe"
                  id = id
                  session_id =
                    session
                    |> Option.map HostJson.serializeToElement
                    |> Option.defaultValue Unchecked.defaultof<JsonElement> }
                : RequestWire.Subscribe
            )
        | Request.HostStatus id -> HostJson.serialize ({ kind = "host_status"; id = id }: RequestWire.HostStatus)
        | Request.DeleteSession(id, session, force) ->
            HostJson.serialize (
                { kind = "delete_session"
                  id = id
                  session_id = session
                  force = Some force }
                : RequestWire.DeleteSession
            )
        | Request.QuitAgent id -> HostJson.serialize ({ kind = "quit_agent"; id = id }: RequestWire.Quit)
        | Request.Settings(id, request) -> SettingsRequest.encode id request
        | Request.ReadHistory(id, request) -> HistoryRead.encode id request
        | Request.Control(id, request) -> ControlRequest.encode id request
        | Request.Rename(id, request) ->
            HostJson.serialize (
                { kind = "rename"
                  id = id
                  session_id = request.session_id
                  title = request.title }
                : RequestWire.Rename
            )
        | Request.Sessions(id, query) -> SessionsQuery.encode id query
        | Request.Profile(id, request) -> ProfileRequest.encode id request
        | Request.Channel(id, request) -> ChannelRequest.encode id request
        | Request.Message message ->
            let selector, session, setup =
                match message.target with
                | MessageTarget.Selector(selector, setup) -> Some selector, None, setup
                | MessageTarget.Session session -> None, Some session, SessionSetup.empty


            HostJson.serialize (
                { kind = "message"
                  id = message.id
                  session = selector
                  session_id = session
                  text = message.text
                  workdir = setup.workdir
                  attachments = Some message.attachments
                  provider = setup.provider
                  instructions = setup.instructions
                  model = setup.model
                  reasoning_effort = setup.reasoning_effort
                  context_only = Some message.context_only
                  profile = setup.profile
                  raw_prompt = setup.raw_prompt
                  tools = setup.tools
                  permission_mode = setup.permission_mode
                  max_budget = setup.max_budget }
                : RequestWire.Submit
            )

    let private replyId (root: JsonElement) =
        let memberText name =
            match
                root.EnumerateObject()
                |> Seq.filter (fun prop -> prop.NameEquals(name: string))
                |> Seq.toList
            with
            | [ prop ] -> StrictJson.text prop.Value
            | _ -> None

        if root.ValueKind = JsonValueKind.Object then
            match memberText HostJson.tag with
            | Some("btw" | "history" | "sessions" | "settings" | "capabilities" | "renamed" | "subscribed" | "host_status" | "deleted" | "profile" | "channel") ->
                memberText "id"
            | _ -> None
        else
            None

    /// Decodes one notification line. A malformed query reply reports its error to the waiting request.
    let decode maximumBytes (line: string) : Result<Notification, string> =
        RequestChecks.parseLine
            maximumBytes
            "Notification is not valid UTF-8 text."
            "Notification exceeds its byte limit."
            line
        |> Result.bind (fun document ->
            use document = document
            let root = document.RootElement

            match HostJson.decode<Notification> root with
            | Ok notification -> Ok notification
            | Error text ->
                match replyId root with
                | Some id ->
                    Ok(
                        Notification.Problem
                            { id = Some id
                              session = None
                              code = ProblemCode.InvalidRequest
                              text = text }
                    )
                | None -> Error text)
