namespace Galatea.Protocol

open System
open System.Text.Json
open System.Text.Json.Serialization
open System.Threading
open System.Threading.Tasks
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow

/// Where a message goes. A selector names a root Session; a new Session needs `workdir`
/// and can choose its model. An existing Session is addressed by its ID alone.
[<RequireQualifiedAccess>]
type MessageTarget =
    | Selector of
        selector: string *
        workdir: string option *
        provider: string option *
        model: string option *
        reasoningEffort: string option *
        instructions: string option
    | Session of id: string

type Message =
    { id: string
      target: MessageTarget
      text: string
      attachments: string list
      context_only: bool }

module Message =
    let private ofSelector pick message =
        match message.target with
        | MessageTarget.Selector(selector, workdir, provider, model, effort, instructions) ->
            pick selector workdir provider model effort instructions
        | MessageTarget.Session _ -> None

    let selector message =
        ofSelector (fun s _ _ _ _ _ -> Some s) message

    let sessionId message =
        match message.target with
        | MessageTarget.Session id -> Some id
        | MessageTarget.Selector _ -> None

    let workdir message =
        ofSelector (fun _ w _ _ _ _ -> w) message

    let provider message =
        ofSelector (fun _ _ p _ _ _ -> p) message

    let instructions message =
        ofSelector (fun _ _ _ _ _ i -> i) message

    let model message =
        ofSelector (fun _ _ _ m _ _ -> m) message

    let reasoningEffort message =
        ofSelector (fun _ _ _ _ e _ -> e) message

type RenameRequest = { session_id: string; title: string }

[<RequireQualifiedAccess>]
type Request =
    | Message of Message
    | Answer of id: string * session: string * question: string * text: string
    | Sessions of id: string * query: SessionsQuery
    | Rename of id: string * request: RenameRequest
    | Control of id: string * request: ControlRequest
    | ReadHistory of id: string * request: HistoryRead
    | Settings of id: string * request: SettingsRequest
    | Subscribe of id: string * session: string option
    | HostStatus of id: string
    | DeleteSession of id: string * session: string * force: bool
    | QuitAgent of id: string

module Request =
    let id =
        function
        | Request.Message message -> message.id
        | Request.Answer(id, _, _, _)
        | Request.Sessions(id, _)
        | Request.Rename(id, _)
        | Request.Control(id, _)
        | Request.ReadHistory(id, _)
        | Request.Settings(id, _)
        | Request.Subscribe(id, _)
        | Request.HostStatus id
        | Request.DeleteSession(id, _, _)
        | Request.QuitAgent id -> id

    let responseKind =
        function
        | Request.Answer _
        | Request.Control _
        | Request.Message _ -> "accepted"
        | Request.ReadHistory _ -> "history"
        | Request.Settings(_, SettingsRequest.Capabilities _) -> "capabilities"
        | Request.Settings _ -> "settings"
        | Request.Sessions _ -> "sessions"
        | Request.Rename _ -> "renamed"
        | Request.Subscribe _ -> "subscribed"
        | Request.HostStatus _ -> "host_status"
        | Request.DeleteSession _ -> "deleted"
        | Request.QuitAgent _ -> "quitting"

/// What kind of failure a `problem` reports. Clients branch on the code; `text` is for people.
[<RequireQualifiedAccess; JsonConverter(typeof<WireValueConverter>)>]
type ProblemCode =
    /// The request could not be decoded or failed validation.
    | InvalidRequest
    /// The host declined the request because of current state, ownership, or a rule.
    | Refused
    /// A request or a reply exceeds a size limit.
    | TooLarge
    /// The host is stopping, or the request did not arrive in time.
    | Unavailable
    /// An unexpected host fault; the host keeps serving other requests.
    | Internal

    member this.key =
        match this with
        | ProblemCode.InvalidRequest -> "invalid_request"
        | ProblemCode.Refused -> "refused"
        | ProblemCode.TooLarge -> "too_large"
        | ProblemCode.Unavailable -> "unavailable"
        | ProblemCode.Internal -> "internal"

    interface IWireValue<ProblemCode> with
        member this.key = this.key

        static member parse value =
            match value with
            | "invalid_request" -> Ok ProblemCode.InvalidRequest
            | "refused" -> Ok ProblemCode.Refused
            | "too_large" -> Ok ProblemCode.TooLarge
            | "unavailable" -> Ok ProblemCode.Unavailable
            | "internal" -> Ok ProblemCode.Internal
            | _ -> Error "is not a known problem code."

type ProtocolProblem =
    { id: string option
      session: string option
      code: ProblemCode
      text: string }

[<RequireQualifiedAccess>]
type Notification =
    | History of id: string * items: HistoryReply
    | Settings of id: string * items: SettingsSnapshot
    | Host of host: HostSnapshot
    | Accepted of id: string * session: string * input: string * sequence: int64
    | Session of snapshot: SessionSnapshot
    /// A stored message: new input, a model turn, a tool result, a summary, or a notice.
    | Message of message: MessageSnapshot
    /// A task changed state.
    | Task of task: TaskSnapshot
    /// Provisional text of the model step that follows message `after`, replaced by the stored turn.
    | Delta of session: string * after: string option * reasoning: bool * text: string
    | Problem of problem: ProtocolProblem
    | StartupNotice of instance: string * index: int * text: string
    | Quitting of id: string
    | Sessions of id: string * items: SessionPage
    | Capabilities of id: string * items: CapabilityPage
    | Renamed of id: string * session: string
    | Subscribed of id: string * session_id: string option
    | HostStatus of id: string * status: HostStatusSnapshot
    | Deleted of id: string * session_id: string * deleted_count: int

module Response =
    let key =
        function
        | Notification.History(id, _) -> Some(id, Some "history")
        | Notification.Accepted(id, _, _, _) -> Some(id, Some "accepted")
        | Notification.Settings(id, _) -> Some(id, Some "settings")
        | Notification.Sessions(id, _) -> Some(id, Some "sessions")
        | Notification.Capabilities(id, _) -> Some(id, Some "capabilities")
        | Notification.Renamed(id, _) -> Some(id, Some "renamed")
        | Notification.Subscribed(id, _) -> Some(id, Some "subscribed")
        | Notification.HostStatus(id, _) -> Some(id, Some "host_status")
        | Notification.Deleted(id, _, _) -> Some(id, Some "deleted")
        | Notification.Quitting id -> Some(id, Some "quitting")
        | Notification.Problem { id = Some id } -> Some(id, None)
        | _ -> None

    let matches request notification =
        match key notification with
        | None -> false
        | Some(id, kind) ->
            let bodyMatches =
                match request, notification with
                | _, Notification.Problem _ -> true
                | Request.Settings(_, SettingsRequest.Capabilities _), Notification.Capabilities _ -> true
                | Request.Settings(_, (SettingsRequest.Get _ | SettingsRequest.Update _)), Notification.Settings _ ->
                    true
                | Request.Settings _, _
                | _, Notification.Settings _ -> false
                | Request.ReadHistory(_, req), Notification.History(_, reply) -> HistoryReply.matches req.view reply
                | Request.ReadHistory _, _
                | _, Notification.History _ -> false
                | Request.Subscribe(_, target), Notification.Subscribed(_, session) -> target.IsSome = session.IsSome
                | Request.Rename(_, req), Notification.Renamed(_, session) -> req.session_id = session
                | Request.Answer(_, session, _, _), Notification.Accepted(_, target, _, _) -> session = target
                | _ -> true

            id = Request.id request
            && (kind.IsNone || kind = Some(Request.responseKind request))
            && bodyMatches

type IClientConnection =
    abstract Read: CancellationToken -> Task<Result<Notification, string> option>
    abstract Send: Request * CancellationToken -> Task<Result<unit, ProtocolProblem>>
    abstract Reconnect: CancellationToken -> Task<Result<IClientConnection, string>>
    abstract Close: unit -> Task

/// Shapes of the single-object client requests. Field names are the JSON member names.
module RequestWire =
    type Answer =
        { kind: string
          id: string
          session_id: string
          question_id: string
          text: string }

    type Quit = { kind: string; id: string }

    type HostStatus = { kind: string; id: string }

    type Subscribe =
        { kind: string
          id: string
          [<JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)>]
          session_id: JsonElement }

    type DeleteSession =
        { kind: string
          id: string
          session_id: string
          force: bool option }

    type Submit =
        { kind: string
          id: string
          session: string option
          session_id: string option
          text: string
          workdir: string option
          attachments: string list option
          provider: string option
          model: string option
          reasoning_effort: string option
          instructions: string option
          context_only: bool option }

    type Rename =
        { kind: string
          id: string
          session_id: string
          title: string }

module Protocol =
    let private identity = RequestChecks.identity

    let private answer id root =
        result {
            let! wire = StrictJson.decodeElement<RequestWire.Answer> root
            let! session = identity "$.session_id" wire.session_id
            let! question = identity "$.question_id" wire.question_id

            let fits =
                RequestChecks.utf8Length wire.text
                |> Option.exists (fun length -> int64 length <= ClientLimits.maxMessageUtf8Bytes)

            do!
                check
                    (not (RequestChecks.isBlank wire.text) && fits)
                    "$.text must be nonempty and fit the message limit."

            return Request.Answer(id, session, question, wire.text)
        }

    let private rename id root =
        result {
            let! wire = StrictJson.decodeElement<RequestWire.Rename> root
            let! session = identity "$.session_id" wire.session_id

            return
                Request.Rename(
                    id,
                    { session_id = session
                      title = wire.title }
                )
        }

    let private messageTarget (wire: RequestWire.Submit) =
        result {
            let! selector = wire.session |> traverseOption (identity "$.session")
            let! sessionId = wire.session_id |> traverseOption (identity "$.session_id")

            match selector, sessionId with
            | Some selector, None ->
                do! RequestChecks.modelOptions wire.provider wire.model wire.reasoning_effort
                let! _ = RequestChecks.instructions wire.instructions

                return
                    MessageTarget.Selector(
                        selector,
                        wire.workdir,
                        wire.provider,
                        wire.model,
                        wire.reasoning_effort,
                        wire.instructions
                    )
            | None, Some id ->
                do!
                    check
                        (wire.workdir.IsNone
                         && wire.provider.IsNone
                         && wire.model.IsNone
                         && wire.reasoning_effort.IsNone
                         && wire.instructions.IsNone)
                        "$.session_id cannot be combined with workdir, provider, model, reasoning_effort, or instructions."

                return MessageTarget.Session id
            | _ -> return! Error "$ requires exactly one of session and session_id."
        }

    let private message id root =
        result {
            let! wire = StrictJson.decodeElement<RequestWire.Submit> root
            let! target = messageTarget wire

            return
                Request.Message
                    { id = id
                      target = target
                      text = wire.text
                      attachments = defaultArg wire.attachments []
                      context_only = defaultArg wire.context_only false }
        }

    let private subscribe id root =
        result {
            let! wire = StrictJson.decodeElement<RequestWire.Subscribe> root
            let! session = RequestChecks.optionalText "$.session_id" wire.session_id
            let! session = session |> traverseOption (identity "$.session_id")
            return Request.Subscribe(id, session)
        }

    let private deleteSession id root =
        result {
            let! wire = StrictJson.decodeElement<RequestWire.DeleteSession> root
            let! session = identity "$.session_id" wire.session_id
            return Request.DeleteSession(id, session, defaultArg wire.force false)
        }

    let private requestCases id =
        [ "answer", answer id
          "quit_agent",
          (fun root ->
              StrictJson.decodeElement<RequestWire.Quit> root
              |> Result.map (fun _ -> Request.QuitAgent id))
          "message", message id
          "sessions", SessionsQuery.decode >> Result.map (fun query -> Request.Sessions(id, query))
          "control",
          ControlRequest.decode
          >> Result.map (fun request -> Request.Control(id, request))
          "settings",
          SettingsRequest.decode
          >> Result.map (fun request -> Request.Settings(id, request))
          "history",
          HistoryRead.decode
          >> Result.map (fun request -> Request.ReadHistory(id, request))
          "rename", rename id
          "subscribe", subscribe id
          "host_status",
          (fun root ->
              StrictJson.decodeElement<RequestWire.HostStatus> root
              |> Result.map (fun _ -> Request.HostStatus id))
          "delete_session", deleteSession id ]

    let private readId (root: JsonElement) =
        match root.EnumerateObject() |> Seq.filter _.NameEquals("id") |> Seq.toList with
        | [ property ] when property.Value.ValueKind = JsonValueKind.String ->
            StrictJson.text property.Value
            |> ofOption "$.id must be valid text."
            |> Result.bind (identity "$.id")
        | [ _ ] -> Error "$.id has the wrong value type"
        | [] -> Error "$.id is required"
        | _ -> Error "$.id is repeated"

    let private problem id text =
        Error
            { id = id
              session = None
              code = ProblemCode.InvalidRequest
              text = text }

    /// Reads `id` first, so that every later failure names the request it belongs to.
    let private decodeRoot (root: JsonElement) =
        if root.ValueKind <> JsonValueKind.Object then
            problem None "$ must be an object"
        else
            match readId root with
            | Error text -> problem None text
            | Ok id ->
                match StrictJson.decodeTaggedElement "kind" (requestCases id) root with
                | Ok request -> Ok request
                | Error text -> problem (Some id) text

    let decode maximumBytes (line: string) : Result<Request, ProtocolProblem> =
        match
            RequestChecks.parseLine
                maximumBytes
                "Input is not valid UTF-8 text."
                "Input line exceeds its byte limit."
                line
        with
        | Error detail -> problem None detail
        | Ok document ->
            use document = document
            decodeRoot document.RootElement

    let encode (notification: Notification) = HostJson.serialize notification

    let encodeStatus (status: HostStatusSnapshot) = HostJson.serialize status
