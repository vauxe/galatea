namespace Galatea.Protocol

open System
open System.Text.Json
open System.Text.Json.Serialization
open System.Threading
open System.Threading.Tasks
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow

type SessionSetup =
    { workdir: string option
      provider: string option
      model: string option
      reasoning_effort: string option
      instructions: string option
      profile: string option
      raw_prompt: bool option
      tools: string list option
      permission_mode: SessionPermissionMode option }

module SessionSetup =
    let empty =
        { workdir = None
          provider = None
          model = None
          reasoning_effort = None
          instructions = None
          profile = None
          raw_prompt = None
          tools = None
          permission_mode = None }

    let internal validateDetails instructions profile tools =
        result {
            let! _ = RequestChecks.instructions instructions
            let! _ = traverseOption (CollaborationChecks.profileName "$.profile") profile
            do! CollaborationChecks.tools tools
        }

    let validate setup =
        RequestChecks.modelOptions setup.provider setup.model setup.reasoning_effort
        |> Result.bind (fun () -> validateDetails setup.instructions setup.profile setup.tools)

/// Where a message goes. A selector names a root Session; a new Session needs a working directory.
[<RequireQualifiedAccess>]
type MessageTarget =
    | Selector of selector: string * setup: SessionSetup
    | Session of id: string

type Message =
    { id: string
      target: MessageTarget
      text: string
      attachments: string list
      context_only: bool }

module Message =
    let selector message =
        match message.target with
        | MessageTarget.Selector(selector, _) -> Some selector
        | MessageTarget.Session _ -> None

    let sessionId message =
        match message.target with
        | MessageTarget.Session id -> Some id
        | MessageTarget.Selector _ -> None

    let private setting pick message =
        match message.target with
        | MessageTarget.Selector(_, setup) -> pick setup
        | MessageTarget.Session _ -> None

    let workdir = setting _.workdir
    let provider = setting _.provider
    let model = setting _.model
    let reasoningEffort = setting _.reasoning_effort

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
    | Profile of id: string * request: ProfileRequest
    | Channel of id: string * request: ChannelRequest
    | Subscribe of id: string * session: string option
    | HostStatus of id: string
    | DeleteSession of id: string * session: string * force: bool
    | QuitAgent of id: string

[<RequireQualifiedAccess>]
type ResponseKind =
    | Accepted
    | History
    | Capabilities
    | Settings
    | Sessions
    | Renamed
    | Profile
    | Channel
    | Subscribed
    | HostStatus
    | Deleted
    | Quitting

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
        | Request.Profile(id, _)
        | Request.Channel(id, _)
        | Request.Subscribe(id, _)
        | Request.HostStatus id
        | Request.DeleteSession(id, _, _)
        | Request.QuitAgent id -> id

    let responseKind =
        function
        | Request.Answer _
        | Request.Control _
        | Request.Message _ -> ResponseKind.Accepted
        | Request.ReadHistory _ -> ResponseKind.History
        | Request.Settings(_, SettingsRequest.Capabilities _) -> ResponseKind.Capabilities
        | Request.Settings _ -> ResponseKind.Settings
        | Request.Sessions _ -> ResponseKind.Sessions
        | Request.Rename _ -> ResponseKind.Renamed
        | Request.Profile _ -> ResponseKind.Profile
        | Request.Channel _ -> ResponseKind.Channel
        | Request.Subscribe _ -> ResponseKind.Subscribed
        | Request.HostStatus _ -> ResponseKind.HostStatus
        | Request.DeleteSession _ -> ResponseKind.Deleted
        | Request.QuitAgent _ -> ResponseKind.Quitting

/// What kind of failure a `problem` reports. Clients branch on the code; `text` is for people.
[<RequireQualifiedAccess; JsonConverter(typeof<WireValueConverter>)>]
type ProblemCode =
    /// The request could not be decoded or failed validation.
    | InvalidRequest
    /// The host declined the request because of current state, ownership, or a rule.
    | Refused
    /// The requested Session does not exist.
    | NotFound
    /// Deleting an open or active Session subtree requires force.
    | ActiveSubtree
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
        | ProblemCode.NotFound -> "not_found"
        | ProblemCode.ActiveSubtree -> "active_subtree"
        | ProblemCode.TooLarge -> "too_large"
        | ProblemCode.Unavailable -> "unavailable"
        | ProblemCode.Internal -> "internal"

    interface IWireValue<ProblemCode> with
        member this.key = this.key

        static member parse value =
            match value with
            | "invalid_request" -> Ok ProblemCode.InvalidRequest
            | "refused" -> Ok ProblemCode.Refused
            | "not_found" -> Ok ProblemCode.NotFound
            | "active_subtree" -> Ok ProblemCode.ActiveSubtree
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
    | Profile of id: string * items: ProfileReply
    | Channel of id: string * items: ChannelReply
    | ChannelUpdated of snapshot: ChannelSnapshot
    | ChannelDeleted of channel_id: string
    | ChannelMessage of channel_id: string * session_id: string option * handle: string * message: ChannelMessage
    | ChannelDelta of channel_id: string * session_id: string * handle: string * text: string
    | Subscribed of id: string * session_id: string option
    | HostStatus of id: string * status: HostStatusSnapshot
    | Deleted of id: string * session_id: string * deleted_count: int

module Response =
    let key =
        function
        | Notification.History(id, _) -> Some(id, Some ResponseKind.History)
        | Notification.Accepted(id, _, _, _) -> Some(id, Some ResponseKind.Accepted)
        | Notification.Settings(id, _) -> Some(id, Some ResponseKind.Settings)
        | Notification.Sessions(id, _) -> Some(id, Some ResponseKind.Sessions)
        | Notification.Capabilities(id, _) -> Some(id, Some ResponseKind.Capabilities)
        | Notification.Renamed(id, _) -> Some(id, Some ResponseKind.Renamed)
        | Notification.Profile(id, _) -> Some(id, Some ResponseKind.Profile)
        | Notification.Channel(id, _) -> Some(id, Some ResponseKind.Channel)
        | Notification.Subscribed(id, _) -> Some(id, Some ResponseKind.Subscribed)
        | Notification.HostStatus(id, _) -> Some(id, Some ResponseKind.HostStatus)
        | Notification.Deleted(id, _, _) -> Some(id, Some ResponseKind.Deleted)
        | Notification.Quitting id -> Some(id, Some ResponseKind.Quitting)
        | Notification.Problem { id = Some id } -> Some(id, None)
        | _ -> None

    let matches request notification =
        match key notification with
        | Some(id, _) when id = Request.id request ->
            match request, notification with
            | _, Notification.Problem _ -> true
            | Request.Message _, Notification.Accepted _
            | Request.Control _, Notification.Accepted _
            | Request.Settings(_, SettingsRequest.Capabilities _), Notification.Capabilities _
            | Request.Settings(_, (SettingsRequest.Get _ | SettingsRequest.Update _)), Notification.Settings _
            | Request.Sessions _, Notification.Sessions _
            | Request.HostStatus _, Notification.HostStatus _
            | Request.DeleteSession _, Notification.Deleted _
            | Request.QuitAgent _, Notification.Quitting _ -> true
            | Request.ReadHistory(_, req), Notification.History(_, reply) -> HistoryReply.matches req.view reply
            | Request.Profile(_, req), Notification.Profile(_, reply) -> ProfileRequest.matches req reply
            | Request.Channel(_, req), Notification.Channel(_, reply) -> ChannelRequest.matches req reply
            | Request.Subscribe(_, target), Notification.Subscribed(_, session) -> target.IsSome = session.IsSome
            | Request.Rename(_, req), Notification.Renamed(_, session) -> req.session_id = session
            | Request.Answer(_, session, _, _), Notification.Accepted(_, target, _, _) -> session = target
            | _ -> false
        | _ -> false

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
          context_only: bool option
          profile: string option
          raw_prompt: bool option
          tools: string list option
          permission_mode: SessionPermissionMode option }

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

            let setup =
                { workdir = wire.workdir
                  provider = wire.provider
                  model = wire.model
                  reasoning_effort = wire.reasoning_effort
                  instructions = wire.instructions
                  profile = wire.profile
                  raw_prompt = wire.raw_prompt
                  tools = wire.tools
                  permission_mode = wire.permission_mode }

            match selector, sessionId with
            | Some selector, None ->
                do! SessionSetup.validate setup
                return MessageTarget.Selector(selector, setup)
            | None, Some id ->
                do! check (setup = SessionSetup.empty) "$.session_id cannot be combined with Session creation options."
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
          "profile",
          ProfileRequest.decode
          >> Result.map (fun request -> Request.Profile(id, request))
          "channel",
          ChannelRequest.decode
          >> Result.map (fun request -> Request.Channel(id, request))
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
