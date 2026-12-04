namespace Galatea.Protocol

open System
open System.Text.Json
open System.Text.Json.Serialization
open System.Threading
open System.Threading.Tasks
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow

[<WireContract("")>]
type SessionSetup =
    {
        workdir: string option
        provider: string option
        model: string option
        reasoning_effort: WirePatch<string>
        instructions: string option
        profile: string option
        raw_prompt: bool option
        tools: string list option
        permission_mode: SessionPermissionMode option
        max_budget: int64 option
    }

module SessionSetup =
    let empty =
        {
            workdir = None
            provider = None
            model = None
            reasoning_effort = None
            instructions = None
            profile = None
            raw_prompt = None
            tools = None
            permission_mode = None
            max_budget = None
        }

    let internal validateDetails instructions profile tools =
        result {
            let! _ = RequestChecks.instructions instructions
            let! _ = traverseOption (RequestChecks.profileName "$.profile") profile
            do! RequestChecks.toolNames "$.tools" tools
        }

    let validate setup =
        result {
            do! RequestChecks.modelOptions setup.provider setup.model (Option.flatten setup.reasoning_effort)
            do! validateDetails setup.instructions setup.profile setup.tools
            do! check (setup.max_budget |> Option.forall (fun limit -> limit > 0L)) "$.max_budget must be positive."
        }

/// Where a message goes. A selector names a root Session; a new Session needs a working directory.
[<RequireQualifiedAccess; WireContract("")>]
type MessageTarget =
    | [<WireCase("", "session", "")>] Selector of selector: string * setup: SessionSetup
    | [<WireCase("", "session_id")>] Session of id: string

[<WireContract("")>]
type Message =
    {
        id: string
        text: string
        [<WireField("attachments=[]")>]
        attachments: string list
        [<WireField("context_only=false")>]
        context_only: bool
        require_idle: bool option
        idle_overrides: IdleOverrides option
        [<WireField("")>]
        target: MessageTarget
    }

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
    let reasoningEffort = setting (_.reasoning_effort >> Option.flatten)

[<WireContract("")>]
type RenameRequest = { session_id: string; title: string }

[<RequireQualifiedAccess; WireContract("kind")>]
type Request =
    | [<WireCase("answer", "id", "session_id", "question_id", "text")>] Answer of
        id: string *
        session: string *
        question: string *
        text: string
    | [<WireCase("quit_agent", "id")>] QuitAgent of id: string
    | [<WireCase("message", "")>] Message of Message
    | [<WireCase("sessions", "id", "")>] Sessions of id: string * query: SessionsQuery
    | [<WireCase("control", "id", "")>] Control of id: string * request: ControlRequest
    | [<WireCase("settings", "id", "")>] Settings of id: string * request: SettingsRequest
    | [<WireCase("history", "id", "")>] ReadHistory of id: string * request: HistoryRead
    | [<WireCase("rename", "id", "")>] Rename of id: string * request: RenameRequest
    | [<WireCase("profile", "id", "")>] Profile of id: string * request: ProfileRequest
    | [<WireCase("worktree", "id", "")>] Worktree of id: string * worktree: WorktreeRequest
    | [<WireCase("group_preset", "id", "")>] GroupPreset of id: string * request: GroupPresetRequest
    | [<WireCase("group", "id", "")>] Group of id: string * request: GroupRequest
    | [<WireCase("subscribe", "id", "session_id?")>] Subscribe of id: string * session: string option
    | [<WireCase("host_status", "id")>] HostStatus of id: string
    | [<WireCase("delete_session", "id", "session_id", "force=false")>] DeleteSession of
        id: string *
        session: string *
        force: bool
    | [<WireCase("btw", "id", "session_id", "question")>] Btw of id: string * session: string * question: string

module Request =
    let (|AnswerPayload|_|) =
        function
        | Request.Answer(_, session, question, text) -> Some(session, question, text)
        | _ -> None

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
        | Request.Worktree(id, _)
        | Request.GroupPreset(id, _)
        | Request.Group(id, _)
        | Request.Subscribe(id, _)
        | Request.Btw(id, _, _)
        | Request.HostStatus id
        | Request.DeleteSession(id, _, _)
        | Request.QuitAgent id -> id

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

    member this.key = WireValues.key this

    interface IWireValue<ProblemCode> with
        member this.key = this.key

        static member parse value =
            WireValues.tryParse<ProblemCode> value
            |> ResultWorkflow.ofOption "is not a known problem code."

type ProtocolProblem =
    {
        id: string option
        session: string option
        code: ProblemCode
        text: string
    }

[<RequireQualifiedAccess>]
type Notification =
    | History of id: string * items: HistoryReply
    | Settings of id: string * items: SettingsSnapshot
    | AvailableModels of id: string * items: AvailableModelsReply
    | Host of host: HostSnapshot
    | Accepted of id: string * session: string * input: string * sequence: int64
    | Session of snapshot: SessionSnapshot
    /// A stored message: new input, a model turn, a tool result, a summary, or a notice.
    | Message of message: MessageSnapshot
    /// A task changed state.
    | Task of task: TaskSnapshot
    /// Provisional text of the model step that follows message `after`, replaced by the stored turn.
    | Delta of session: string * after: string option * reasoning: bool * text: string
    | TurnFinished of session: string * input: string
    | Problem of problem: ProtocolProblem
    | StartupNotice of instance: string * index: int * text: string
    | Quitting of id: string
    | Sessions of id: string * items: SessionPage
    | Capabilities of id: string * items: CapabilityPage
    | ToolCatalogChanged
    | Renamed of id: string * session: string
    | Profile of id: string * items: ProfileReply
    | Worktree of id: string * worktree: WorktreeReply
    | GroupPreset of id: string * items: GroupPresetReply
    | Group of id: string * items: GroupReply
    | GroupUpdated of snapshot: GroupSnapshot
    | GroupDeleted of group_id: string
    | GroupMessage of group_id: string * session_id: string option * handle: string * message: GroupMessage
    | GroupDelta of group_id: string * session_id: string * handle: string * text: string
    | Subscribed of id: string * session_id: string option
    | Btw of id: string * session: string * answer: string
    | HostStatus of id: string * status: HostStatusSnapshot
    | Deleted of id: string * session_id: string * deleted_count: int

module Response =
    let requestId =
        function
        | Notification.History(id, _) -> Some id
        | Notification.Accepted(id, _, _, _) -> Some id
        | Notification.Settings(id, _) -> Some id
        | Notification.AvailableModels(id, _) -> Some id
        | Notification.Sessions(id, _) -> Some id
        | Notification.Capabilities(id, _) -> Some id
        | Notification.Renamed(id, _) -> Some id
        | Notification.Profile(id, _) -> Some id
        | Notification.Worktree(id, _) -> Some id
        | Notification.GroupPreset(id, _) -> Some id
        | Notification.Group(id, _) -> Some id
        | Notification.Subscribed(id, _) -> Some id
        | Notification.Btw(id, _, _) -> Some id
        | Notification.HostStatus(id, _) -> Some id
        | Notification.Deleted(id, _, _) -> Some id
        | Notification.Quitting id -> Some id
        | Notification.Problem { id = Some id } -> Some id
        | _ -> None

    let matches request notification =
        match requestId notification with
        | Some id when id = Request.id request ->
            match request, notification with
            | _, Notification.Problem _ -> true
            | Request.Message _, Notification.Accepted _
            | Request.Control _, Notification.Accepted _
            | Request.Settings(_, SettingsRequest.Capabilities _), Notification.Capabilities _
            | Request.Settings(_, (SettingsRequest.Get _ | SettingsRequest.Update _ | SettingsRequest.Reload)),
              Notification.Settings _
            | Request.Sessions _, Notification.Sessions _
            | Request.Rename _, Notification.Renamed _
            | Request.HostStatus _, Notification.HostStatus _
            | Request.DeleteSession _, Notification.Deleted _
            | Request.QuitAgent _, Notification.Quitting _ -> true
            | Request.Settings(_, SettingsRequest.AvailableModels provider), Notification.AvailableModels(_, reply) ->
                provider = reply.provider
            | Request.Btw(_, session, _), Notification.Btw(_, target, _) -> target = session
            | Request.ReadHistory(_, req), Notification.History(_, reply) -> HistoryReply.matches req.view reply
            | Request.Profile(_, req), Notification.Profile(_, reply) -> ProfileRequest.matches req reply
            | Request.Worktree(_, req), Notification.Worktree(_, reply) -> WorktreeRequest.matches req reply
            | Request.GroupPreset(_, req), Notification.GroupPreset(_, reply) -> GroupPresetRequest.matches req reply
            | Request.Group(_, req), Notification.Group(_, reply) -> GroupRequest.matches req reply
            | Request.Subscribe(_, target), Notification.Subscribed(_, session) -> target.IsSome = session.IsSome
            | Request.Answer(_, _, question, _), Notification.Accepted(_, _, input, _) -> question = input
            | _ -> false
        | _ -> false

type IClientConnection =
    abstract Read: CancellationToken -> Task<Result<Notification, string> option>
    abstract Send: Request * CancellationToken -> Task<Result<unit, ProtocolProblem>>
    abstract Reconnect: CancellationToken -> Task<Result<IClientConnection, string>>
    abstract Close: unit -> Task

module Protocol =
    let private validate request =
        result {
            match request with
            | Request.Message message ->
                match message.target with
                | MessageTarget.Selector(selector, setup) ->
                    let! _ = RequestChecks.identity "$.session" selector
                    do! SessionSetup.validate setup
                | MessageTarget.Session session ->
                    let! _ = RequestChecks.identity "$.session_id" session
                    ()

                match message.idle_overrides with
                | Some overrides ->
                    do! check (message.require_idle = Some true) "$.idle_overrides requires $.require_idle to be true."

                    do!
                        check
                            (overrides.max_budget |> Option.forall (fun limit -> limit > 0L))
                            "$.idle_overrides.max_budget must be positive."

                    let! _ = traverseOption BindingRequest.validate overrides.binding
                    ()
                | None -> ()

                return request
            | Request.Answer(_, session, question, text) ->
                do! RequestChecks.answer session question text
                return request
            | Request.Rename(id, rename) ->
                let! session = RequestChecks.identity "$.session_id" rename.session_id
                return Request.Rename(id, { rename with session_id = session })
            | Request.Subscribe(_, session) ->
                let! _ = traverseOption (RequestChecks.identity "$.session_id") session
                return request
            | Request.DeleteSession(_, session, _) ->
                let! _ = RequestChecks.identity "$.session_id" session
                return request
            | Request.Btw(_, session, question) ->
                let! _ = RequestChecks.identity "$.session_id" session

                let! _ =
                    RequestChecks.boundedText "$.question" ClientLimits.maxQuestionUtf8Bytes question

                return request
            | Request.Sessions(id, query) ->
                let! query = SessionsQuery.validate query
                return Request.Sessions(id, query)
            | Request.Control(id, control) ->
                let! control = ControlRequest.validate control
                return Request.Control(id, control)
            | Request.ReadHistory(id, history) ->
                let! history = HistoryRead.validate history
                return Request.ReadHistory(id, history)
            | Request.Settings(id, settings) ->
                let! settings = SettingsRequest.validate settings
                return Request.Settings(id, settings)
            | Request.Profile(id, profile) ->
                let! profile = ProfileRequest.validate profile
                return Request.Profile(id, profile)
            | Request.Worktree(id, req) ->
                let! req = WorktreeRequest.validate req
                return Request.Worktree(id, req)
            | Request.GroupPreset(id, group_preset) ->
                let! group_preset = GroupPresetRequest.validate group_preset
                return Request.GroupPreset(id, group_preset)
            | Request.Group(id, group) ->
                let! group = GroupRequest.validate group
                return Request.Group(id, group)
            | Request.HostStatus _
            | Request.QuitAgent _ -> return request
        }

    let private readId =
        function
        | ValueSome(value: JsonElement) when value.ValueKind = JsonValueKind.String ->
            StrictJson.text value
            |> ofOption "$.id must be valid text."
            |> Result.bind (RequestChecks.identity "$.id")
        | ValueSome _ -> Error "$.id has the wrong value type"
        | ValueNone -> Error "$.id is required"

    let private problem id text =
        Error
            {
                id = id
                session = None
                code = ProblemCode.InvalidRequest
                text = text
            }

    /// Reads `id` first, so that every later failure names the request it belongs to.
    let private decodeRoot (root: JsonElement) =
        if root.ValueKind <> JsonValueKind.Object then
            problem None "$ must be an object"
        else
            match WireContract.collect root with
            | Ok properties ->
                let id =
                    match properties.TryGetValue "id" with
                    | true, value -> ValueSome value
                    | false, _ -> ValueNone

                match readId id with
                | Error text -> problem None text
                | Ok id ->
                    match HostJson.decodeProperties<Request> properties |> Result.bind validate with
                    | Ok request -> Ok request
                    | Error text -> problem (Some id) text
            | Error text ->
                // Collection stops at the first malformed member. The id may occur later in the object.
                match StrictJson.uniqueProperty "id" root |> Result.bind readId with
                | Error identityError -> problem None identityError
                | Ok id -> problem (Some id) text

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

    let encodeWorktreeReply (reply: WorktreeReply) = HostJson.serialize reply
