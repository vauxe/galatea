namespace Galatea.Protocol

open System
open System.Text.Json
open System.Text.Json.Serialization
open System.Threading
open System.Threading.Tasks
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow

type SessionSetup =
    {
        workdir: string option
        provider: string option
        model: string option
        reasoning_effort: Change<string>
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
            reasoning_effort = Change.Keep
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
            do! RequestChecks.modelOptions setup.provider setup.model (Change.apply None setup.reasoning_effort)
            do! validateDetails setup.instructions setup.profile setup.tools
            do! check (setup.max_budget |> Option.forall (fun limit -> limit > 0L)) "$.max_budget must be positive."
        }

/// Where a message goes. A selector names a root Session; a new Session needs a working directory.
[<RequireQualifiedAccess>]
type MessageTarget =
    | Selector of selector: string * setup: SessionSetup
    | Session of id: string

[<RequireQualifiedAccess>]
type MessageAdmission =
    | Default
    | Queue
    | RequireIdle of IdleOverrides option

type Message =
    {
        id: string
        text: string
        attachments: string list
        context_only: bool
        admission: MessageAdmission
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
    let reasoningEffort = setting (_.reasoning_effort >> Change.apply None)

type RenameRequest = { session_id: string; title: string }

[<RequireQualifiedAccess>]
type Request =
    | Answer of id: string * session: string * question: string * text: string
    | QuitAgent of id: string
    | Message of Message
    | GetSession of id: string * target: string
    | ContinueSession of id: string * workdir: string
    | Sessions of id: string * query: SessionsQuery
    | Control of id: string * request: ControlRequest
    | Settings of id: string * request: SettingsRequest
    | ReadHistory of id: string * request: HistoryRead
    | Rename of id: string * request: RenameRequest
    | Profile of id: string * request: ProfileRequest
    | Worktree of id: string * worktree: WorktreeRequest
    | GroupPreset of id: string * request: GroupPresetRequest
    | Group of id: string * request: GroupRequest
    | SubscribeSession of id: string * session: string
    | Subscribe of id: string * session: string option
    | HostStatus of id: string * cursor: string option * page_size: int option
    | DeleteSession of id: string * session: string * force: bool
    | Btw of id: string * session: string * question: string

module Request =
    let (|SessionSubscription|_|) =
        function
        | Request.Subscribe(id, target) -> Some(id, target)
        | Request.SubscribeSession(id, session) -> Some(id, Some session)
        | _ -> None

    let (|AnswerPayload|_|) =
        function
        | Request.Answer(_, session, question, text) -> Some(session, question, text)
        | _ -> None

    let id =
        function
        | Request.Message message -> message.id
        | Request.Answer(id, _, _, _)
        | Request.GetSession(id, _)
        | Request.ContinueSession(id, _)
        | Request.Sessions(id, _)
        | Request.Rename(id, _)
        | Request.Control(id, _)
        | Request.ReadHistory(id, _)
        | Request.Settings(id, _)
        | Request.Profile(id, _)
        | Request.Worktree(id, _)
        | Request.GroupPreset(id, _)
        | Request.Group(id, _)
        | Request.SubscribeSession(id, _)
        | Request.Subscribe(id, _)
        | Request.Btw(id, _, _)
        | Request.HostStatus(id, _, _)
        | Request.DeleteSession(id, _, _)
        | Request.QuitAgent id -> id

/// What kind of failure a `problem` reports. Clients branch on the code; `text` is for people.
[<RequireQualifiedAccess>]
type ProblemCode =
    /// The request could not be decoded or failed validation.
    | InvalidRequest
    /// The host declined the request because of current state, ownership, or a rule.
    | Refused
    | Conflict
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
        | ProblemCode.Conflict -> "conflict"
        | ProblemCode.NotFound -> "not_found"
        | ProblemCode.ActiveSubtree -> "active_subtree"
        | ProblemCode.TooLarge -> "too_large"
        | ProblemCode.Unavailable -> "unavailable"
        | ProblemCode.Internal -> "internal"


[<RequireQualifiedAccess>]
type ProblemOwner =
    | Request of string
    | Session of string
    | Host

module ProblemOwner =
    let ofRequest =
        Option.map ProblemOwner.Request >> Option.defaultValue ProblemOwner.Host

type ProtocolProblem =
    {
        owner: ProblemOwner
        code: ProblemCode
        text: string
    }

    member this.id =
        match this.owner with
        | ProblemOwner.Request id -> Some id
        | _ -> None

    member this.session =
        match this.owner with
        | ProblemOwner.Session id -> Some id
        | _ -> None

[<RequireQualifiedAccess>]
type AdmissionKind =
    | Message
    | Control
    | Answer

[<RequireQualifiedAccess>]
type HostReply =
    | History of id: string * session: string * items: HistoryReply
    | Settings of id: string * items: SettingsSnapshot
    | AvailableModels of id: string * items: AvailableModelsReply
    | Accepted of operation: AdmissionKind * id: string * session: string * input: string * sequence: int64
    | Quitting of id: string
    | SessionDetail of id: string * detail: SessionDetail
    | Sessions of id: string * items: SessionPage
    | Capabilities of id: string * items: CapabilityPage
    | Renamed of id: string * session: string
    | Profile of id: string * items: ProfileReply
    | Worktree of id: string * worktree: WorktreeReply
    | GroupPreset of id: string * items: GroupPresetReply
    | Group of id: string * items: GroupReply
    | Subscribed of id: string * session_id: string option
    | Btw of id: string * session: string * answer: string
    | HostStatus of id: string * status: HostStatusSnapshot
    | Deleted of id: string * session_id: string * deleted_count: int

[<RequireQualifiedAccess>]
type HostEvent =
    | Host of host: HostSnapshot
    | SummaryUpdated of SessionListEntry
    | SessionRemoved of session_id: string
    | Session of snapshot: SessionDetail
    | Message of message: MessageSnapshot
    | Task of task: TaskSnapshot
    | Delta of session: string * after: string option * reasoning: bool * text: string
    | TurnFinished of session: string * input: string
    | StartupNotice of instance: string * index: int * text: string
    | ToolCatalogChanged
    | Stopping
    | GroupUpdated of snapshot: GroupSnapshot
    | GroupDeleted of group_id: string
    | GroupMessage of group_id: string * session_id: string option * handle: string * message: GroupMessage
    | GroupDelta of group_id: string * session_id: string * handle: string * text: string

[<RequireQualifiedAccess>]
type ServerFrame =
    | Reply of HostReply
    | Event of HostEvent
    | Problem of ProtocolProblem

module SessionTarget =
    let ofSelector (selector: string) =
        let hash =
            Security.Cryptography.SHA256.HashData(Text.Encoding.UTF8.GetBytes("root\n" + selector))

        "s" + Convert.ToHexStringLower(hash.AsSpan(0, 16))

    let canonicalName (name: string) =
        let guid =
            if name.Length = 33 && name[0] = 's' then
                name.AsSpan(1)
            else
                name.AsSpan()

        Guid.TryParseExact(guid, "N".AsSpan()) |> fst

    let fromName name =
        if canonicalName name then name else ofSelector name

    let matches name id =
        id = name || (not (canonicalName name) && id = ofSelector name)

module Response =
    let requestId =
        function
        | ServerFrame.Reply(HostReply.SessionDetail(id, _)) -> Some id
        | ServerFrame.Reply(HostReply.History(id, _, _)) -> Some id
        | ServerFrame.Reply(HostReply.Accepted(_, id, _, _, _)) -> Some id
        | ServerFrame.Reply(HostReply.Settings(id, _)) -> Some id
        | ServerFrame.Reply(HostReply.AvailableModels(id, _)) -> Some id
        | ServerFrame.Reply(HostReply.Sessions(id, _)) -> Some id
        | ServerFrame.Reply(HostReply.Capabilities(id, _)) -> Some id
        | ServerFrame.Reply(HostReply.Renamed(id, _)) -> Some id
        | ServerFrame.Reply(HostReply.Profile(id, _)) -> Some id
        | ServerFrame.Reply(HostReply.Worktree(id, _)) -> Some id
        | ServerFrame.Reply(HostReply.GroupPreset(id, _)) -> Some id
        | ServerFrame.Reply(HostReply.Group(id, _)) -> Some id
        | ServerFrame.Reply(HostReply.Subscribed(id, _)) -> Some id
        | ServerFrame.Reply(HostReply.Btw(id, _, _)) -> Some id
        | ServerFrame.Reply(HostReply.HostStatus(id, _)) -> Some id
        | ServerFrame.Reply(HostReply.Deleted(id, _, _)) -> Some id
        | ServerFrame.Reply(HostReply.Quitting id) -> Some id
        | ServerFrame.Problem { owner = ProblemOwner.Request id } -> Some id
        | _ -> None

    let consistent =
        function
        | ServerFrame.Reply(HostReply.History(_, session, HistoryReply.Conversation page)) ->
            List.forall (fun (row: MessageSnapshot) -> row.session = session) page.messages
            && List.forall (fun (row: TaskSnapshot) -> row.session = session) page.tasks
        | ServerFrame.Reply(HostReply.History(_, session, HistoryReply.RequestPreview preview)) ->
            preview.preview_at_current_head.session = session
        | ServerFrame.Reply(HostReply.Group(_, GroupReply.History page)) -> GroupHistory.advances 0L page
        | ServerFrame.Event(HostEvent.GroupMessage(group, session, handle, row)) ->
            row.group_id = group && row.session_id = session && row.handle = handle
        | _ -> true

    let mismatch =
        "Protocol error: the reply operation or target does not match its request."

    let matches request notification =
        match requestId notification with
        | Some id when id = Request.id request && consistent notification ->
            match request, notification with
            | _, ServerFrame.Problem _ -> true
            | Request.Message message, ServerFrame.Reply(HostReply.Accepted(AdmissionKind.Message, _, target, _, _)) ->
                match message.target with
                | MessageTarget.Session id -> id = target
                | MessageTarget.Selector(selector, _) -> SessionTarget.ofSelector selector = target
            | Request.Control(_, control), ServerFrame.Reply(HostReply.Accepted(AdmissionKind.Control, _, target, _, _)) ->
                (match control with
                 | ControlRequest.Fork(_, selector, _) -> SessionTarget.ofSelector selector = target
                 | ControlRequest.Cancel(name, _)
                 | ControlRequest.Close name
                 | ControlRequest.Compact(name, _)
                 | ControlRequest.Rewind(name, _)
                 | ControlRequest.Budget(name, _)
                 | ControlRequest.Bind(name, _) -> name = target)
            | Request.Settings(_, SettingsRequest.Capabilities q), ServerFrame.Reply(HostReply.Capabilities(_, page)) ->
                q.session_id = page.session_id
            | Request.ContinueSession _, ServerFrame.Reply(HostReply.SessionDetail _) -> true
            | Request.GetSession(_, target), ServerFrame.Reply(HostReply.SessionDetail(_, detail)) ->
                target = detail.session
            | Request.Rename(_, rename), ServerFrame.Reply(HostReply.Renamed(_, target)) -> rename.session_id = target
            | Request.DeleteSession(_, name, _), ServerFrame.Reply(HostReply.Deleted(_, target, _)) -> name = target
            | Request.Sessions(_, query), ServerFrame.Reply(HostReply.Sessions(_, page)) ->
                match query.session_id, page.entries with
                | None, _
                | Some _, [] -> true
                | Some id, [ entry ] -> entry.snapshot.session = id
                | Some _, _ -> false
            | Request.Settings(_, (SettingsRequest.Get _ | SettingsRequest.Update _ | SettingsRequest.Reload)),
              ServerFrame.Reply(HostReply.Settings _)
            | Request.HostStatus _, ServerFrame.Reply(HostReply.HostStatus _)
            | Request.QuitAgent _, ServerFrame.Reply(HostReply.Quitting _) -> true
            | Request.Settings(_, SettingsRequest.AvailableModels provider),
              ServerFrame.Reply(HostReply.AvailableModels(_, reply)) -> provider = reply.provider
            | Request.Btw(_, session, _), ServerFrame.Reply(HostReply.Btw(_, target, _)) -> target = session
            | Request.ReadHistory(_, req), ServerFrame.Reply(HostReply.History(_, session, reply)) ->
                req.session = session && HistoryReply.matches req.view reply
            | Request.Profile(_, req), ServerFrame.Reply(HostReply.Profile(_, reply)) ->
                ProfileRequest.matches req reply
            | Request.Worktree(_, req), ServerFrame.Reply(HostReply.Worktree(_, reply)) ->
                WorktreeRequest.matches req reply
            | Request.GroupPreset(_, req), ServerFrame.Reply(HostReply.GroupPreset(_, reply)) ->
                GroupPresetRequest.matches req reply
            | Request.Group(_, req), ServerFrame.Reply(HostReply.Group(_, reply)) -> GroupRequest.matches req reply
            | Request.SubscribeSession(_, id), ServerFrame.Reply(HostReply.Subscribed(_, session)) -> session = Some id
            | Request.Subscribe(_, target), ServerFrame.Reply(HostReply.Subscribed(_, session)) ->
                Option.map2 SessionTarget.matches target session = Some true
                || (target.IsNone && session.IsNone)
            | Request.Answer(_, name, question, _),
              ServerFrame.Reply(HostReply.Accepted(AdmissionKind.Answer, _, target, input, _)) ->
                question = input && name = target
            | _ -> false
        | _ -> false

[<RequireQualifiedAccess>]
type ClientReadError =
    | Connection of string
    | InvalidReply of id: string * reason: string

    member this.text =
        match this with
        | ClientReadError.Connection reason
        | ClientReadError.InvalidReply(_, reason) -> reason

type IClientConnection =
    abstract Read: CancellationToken -> Task<Result<ServerFrame, ClientReadError> option>
    abstract Send: Request * CancellationToken -> Task<Result<unit, ProtocolProblem>>
    abstract Reconnect: CancellationToken -> Task<Result<IClientConnection, string>>
    abstract Close: unit -> Task
