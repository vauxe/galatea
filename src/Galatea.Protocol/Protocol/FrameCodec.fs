module internal Galatea.Protocol.FrameCodec

open Galatea.App.Common
open ProtocolFields
open ProtocolCodecs

module J = JsonCodec

let version = 6

let private field name codec = J.record id |> J.req name codec id
let private empty = J.record () |> J.objectCodec

let private pair first second =
    J.record (fun a b -> a, b) |> first fst |> second snd

let private triple first second third =
    J.record (fun a b c -> a, b, c)
    |> first (fun (a, _, _) -> a)
    |> second (fun (_, b, _) -> b)
    |> third (fun (_, _, c) -> c)

let private envelope family fields =
    fields
    |> J.literalField "v" version J.int
    |> J.literalField "type" family J.string

let private correlated family =
    J.record (fun id payload -> id, payload)
    |> envelope family
    |> J.req "id" identity fst

let private register (cases: ResizeArray<_>) name inject codec =
    let variant, write = J.variant name inject codec
    cases.Add variant
    write

let private variants discriminatorPath discriminate define =
    let cases = ResizeArray()
    let select = define cases
    J.variants discriminatorPath discriminate (List.ofSeq cases) select

let private requestCase cases name args inject =
    correlated "request"
    |> J.literalField "op" name J.string
    |> J.req "args" args snd
    |> J.objectCodec
    |> register cases name inject

let private eventCase cases name data inject =
    J.record id
    |> envelope "event"
    |> J.literalField "event" name J.string
    |> J.req "data" data id
    |> J.objectCodec
    |> register cases name inject

let private replyCase cases name build inject =
    let result = build (J.literalField "op" name J.string) |> J.objectCodec

    correlated "reply"
    |> J.req "result" result snd
    |> J.objectCodec
    |> register cases name (fun (id, payload) -> id, inject payload)

let request: J.Codec<Request> =
    variants [ "op" ] (StrictJson.tryTextProperty "op") (fun cases ->
        let add name args inject = requestCase cases name args inject
        let addObject name fields inject = add name (J.objectCodec fields) inject

        let writeGetSession =
            addObject "session.get" (field "target" identity) Request.GetSession

        let writeContinueSession =
            addObject "session.continue" (field "workdir" AbsolutePath.codec) Request.ContinueSession

        let writeAnswer =
            let fields =
                triple
                    (J.req "session" identity)
                    (J.req "question" identity)
                    (J.req "text" (boundedNonblank (int ClientLimits.maxMessageUtf8Bytes)))

            addObject "session.answer" fields (fun (id, (session, question, text)) ->
                Request.Answer(id, session, question, text))

        let writeQuitAgent = add "host.quit" empty (fun (id, ()) -> Request.QuitAgent id)

        let writeMessage =
            let args =
                J.record (fun text attachments contextOnly requireIdle overrides target ->
                    text, attachments, contextOnly, requireIdle, overrides, target)
                |> J.req "text" (J.utf8String (int ClientLimits.maxMessageUtf8Bytes)) (fun (text, _, _, _, _, _) ->
                    text)
                |> J.req "attachments" (J.list J.string) (fun (_, attachments, _, _, _, _) -> attachments)
                |> J.req "context_only" J.bool (fun (_, _, contextOnly, _, _, _) -> contextOnly)
                |> J.opt "require_idle" J.bool (fun (_, _, _, requireIdle, _, _) -> requireIdle)
                |> J.opt "idle_overrides" idleOverrides (fun (_, _, _, _, overrides, _) -> overrides)
                |> J.req "target" messageTarget (fun (_, _, _, _, _, target) -> target)
                |> J.objectCodec
                |> J.requiresTrue "idle_overrides" "require_idle" (fun (_, _, _, requireIdle, overrides, _) ->
                    overrides.IsNone || requireIdle = Some true)

            add "session.message" args (fun (id, (text, attachments, contextOnly, requireIdle, overrides, target)) ->
                Request.Message
                    {
                        id = id
                        text = text
                        attachments = attachments
                        context_only = contextOnly
                        admission =
                            if requireIdle = Some true then
                                MessageAdmission.RequireIdle overrides
                            else
                                MessageAdmission.Default
                        target = target
                    })

        let writeSessions = add "session.list" sessionsQuery Request.Sessions
        let writeControl = add "session.control" controlRequest Request.Control
        let writeSettings = add "settings" settingsRequest Request.Settings
        let writeReadHistory = add "session.history" historyRead Request.ReadHistory
        let writeRename = add "session.rename" renameRequest Request.Rename
        let writeProfile = add "profile" profileRequest Request.Profile
        let writeWorktree = add "worktree" worktreeRequest Request.Worktree
        let writeGroupPreset = add "group.preset" groupPresetRequest Request.GroupPreset
        let writeGroup = add "group" groupRequest Request.Group

        let writeSubscribe =
            let args =
                pair (J.opt "session_id" identity) (J.opt "canonical_id" identity)
                |> J.objectCodec
                |> J.exclusiveFields "session_id" "canonical_id" (fun (selector, canonical) ->
                    selector.IsSome && canonical.IsSome)

            add "session.subscribe" args (fun (id, (selector, canonical)) ->
                match canonical with
                | Some session -> Request.SubscribeSession(id, session)
                | None -> Request.Subscribe(id, selector))

        let writeHostStatus =
            let fields = pair (J.opt "cursor" statusCursor) (J.opt "page_size" (sizedPage 1024))
            addObject "host.status" fields (fun (id, (cursor, size)) -> Request.HostStatus(id, cursor, size))

        let writeDeleteSession =
            let fields = pair (J.req "session_id" identity) (J.req "force" J.bool)
            addObject "session.delete" fields (fun (id, (session, force)) -> Request.DeleteSession(id, session, force))

        let writeBtw =
            let fields =
                pair
                    (J.req "session_id" identity)
                    (J.req "question" (boundedNonblank ClientLimits.maxQuestionUtf8Bytes))

            addObject "session.btw" fields (fun (id, (session, question)) -> Request.Btw(id, session, question))

        function
        | Request.Answer(id, session, question, text) -> writeAnswer (id, (session, question, text))
        | Request.QuitAgent id -> writeQuitAgent (id, ())
        | Request.Message m ->
            let idle, overrides =
                match m.admission with
                | MessageAdmission.Default -> None, None
                | MessageAdmission.RequireIdle overrides -> Some true, overrides

            writeMessage (m.id, (m.text, m.attachments, m.context_only, idle, overrides, m.target))
        | Request.GetSession(id, target) -> writeGetSession (id, target)
        | Request.ContinueSession(id, workdir) -> writeContinueSession (id, workdir)
        | Request.Sessions(id, query) -> writeSessions (id, query)
        | Request.Control(id, request) -> writeControl (id, request)
        | Request.Settings(id, request) -> writeSettings (id, request)
        | Request.ReadHistory(id, request) -> writeReadHistory (id, request)
        | Request.Rename(id, request) -> writeRename (id, request)
        | Request.Profile(id, request) -> writeProfile (id, request)
        | Request.Worktree(id, request) -> writeWorktree (id, request)
        | Request.GroupPreset(id, request) -> writeGroupPreset (id, request)
        | Request.Group(id, request) -> writeGroup (id, request)
        | Request.Subscribe(id, selector) -> writeSubscribe (id, (selector, None))
        | Request.SubscribeSession(id, session) -> writeSubscribe (id, (None, Some session))
        | Request.HostStatus(id, cursor, size) -> writeHostStatus (id, (cursor, size))
        | Request.DeleteSession(id, session, force) -> writeDeleteSession (id, (session, force))
        | Request.Btw(id, session, question) -> writeBtw (id, (session, question)))

let event: J.Codec<HostEvent> =
    variants [ "event" ] (StrictJson.tryTextProperty "event") (fun cases ->
        let add name data inject = eventCase cases name data inject
        let addObject name fields inject = add name (J.objectCodec fields) inject

        let writeSummary = add "session.updated" sessionListEntry HostEvent.SummaryUpdated

        let writeRemove =
            addObject "session.removed" (field "session_id" identity) HostEvent.SessionRemoved

        let writeHost = add "host.hello" hostSnapshot HostEvent.Host
        let writeSession = add "session.detail" sessionDetail HostEvent.Session
        let writeMessage = add "session.message" messageSnapshot HostEvent.Message
        let writeTask = add "session.task" taskSnapshot HostEvent.Task

        let writeDelta =
            let fields =
                J.record (fun session after reasoning text -> session, after, reasoning, text)
                |> J.req "session" identity (fun (session, _, _, _) -> session)
                |> J.opt "after" J.string (fun (_, after, _, _) -> after)
                |> J.req "reasoning" J.bool (fun (_, _, reasoning, _) -> reasoning)
                |> J.req "text" J.string (fun (_, _, _, text) -> text)

            addObject "session.delta" fields HostEvent.Delta

        let writeTurnFinished =
            addObject "turn_finished" (pair (J.req "session" identity) (J.req "input" identity)) HostEvent.TurnFinished

        let writeStartupNotice =
            let fields =
                triple (J.req "instance" J.string) (J.req "index" J.int) (J.req "text" J.string)

            addObject "host.notice" fields HostEvent.StartupNotice

        let writeToolCatalogChanged =
            add "tools.changed" empty (fun () -> HostEvent.ToolCatalogChanged)

        let writeStopping = add "host.stopping" empty (fun () -> HostEvent.Stopping)
        let writeGroupUpdated = add "group.updated" groupSnapshot HostEvent.GroupUpdated

        let writeGroupDeleted =
            addObject "group.deleted" (field "group_id" identity) HostEvent.GroupDeleted

        let writeGroupMessage = add "group.message" groupMessage HostEvent.GroupMessage

        function
        | HostEvent.SummaryUpdated entry -> writeSummary entry
        | HostEvent.SessionRemoved id -> writeRemove id
        | HostEvent.Host host -> writeHost host
        | HostEvent.Session snapshot -> writeSession snapshot
        | HostEvent.Message message -> writeMessage message
        | HostEvent.Task task -> writeTask task
        | HostEvent.Delta(session, after, reasoning, text) -> writeDelta (session, after, reasoning, text)
        | HostEvent.TurnFinished(session, input) -> writeTurnFinished (session, input)
        | HostEvent.StartupNotice(instance, index, text) -> writeStartupNotice (instance, index, text)
        | HostEvent.Stopping -> writeStopping ()
        | HostEvent.ToolCatalogChanged -> writeToolCatalogChanged ()
        | HostEvent.GroupUpdated snapshot -> writeGroupUpdated snapshot
        | HostEvent.GroupDeleted groupId -> writeGroupDeleted groupId
        | HostEvent.GroupMessage message -> writeGroupMessage message)

let reply: J.Codec<string * HostReply> =
    let discriminate =
        StrictJson.tryProperty "result" >> Option.bind (StrictJson.tryTextProperty "op")

    variants [ "result"; "op" ] discriminate (fun cases ->
        let add name fields inject =
            replyCase cases name (fun tag -> tag fields) inject

        let addItems name codec inject = add name (field "items" codec) inject

        // The session.get result puts its discriminator before the payload.
        let writeDetail =
            replyCase
                cases
                "session.get"
                (fun tag -> J.record id |> tag |> J.req "detail" sessionDetail id)
                HostReply.SessionDetail

        let writeHistory =
            add "session.history" (pair (J.req "session" identity) (J.req "items" historyReply)) HostReply.History

        let writeSettings = addItems "settings" settingsSnapshot HostReply.Settings

        let writeAvailableModels =
            addItems "settings.available_models" availableModelsReply HostReply.AvailableModels

        let admission op kind inputCodec =
            let fields =
                triple (J.req "session" identity) (J.req "input" inputCodec) (J.req "sequence" J.int64)

            add op fields (fun (session, input, sequence) -> HostReply.Accepted(kind, session, input, sequence))

        let writeMessage = admission "session.message" AdmissionKind.Message recordIdentity
        let writeControl = admission "session.control" AdmissionKind.Control J.string
        let writeAnswer = admission "session.answer" AdmissionKind.Answer J.string
        let writeQuitting = add "host.quit" (J.record ()) (fun () -> HostReply.Quitting)

        let writeSessions = addItems "session.list" sessionPage HostReply.Sessions

        let writeCapabilities =
            addItems "settings.capabilities" capabilityPage HostReply.Capabilities

        let writeRenamed = add "session.rename" (field "session" identity) HostReply.Renamed
        let writeProfile = addItems "profile" profileReply HostReply.Profile

        let writeWorktree =
            add "worktree" (field "worktree" worktreeReply) HostReply.Worktree

        let writeGroupPreset =
            addItems "group.preset" groupPresetReply HostReply.GroupPreset

        let writeGroup = addItems "group" groupReply HostReply.Group

        let writeSubscribed =
            add "session.subscribe" (J.record id |> J.opt "session_id" identity id) HostReply.Subscribed

        let writeBtw =
            add "session.btw" (pair (J.req "session" identity) (J.req "answer" J.string)) HostReply.Btw

        let writeHostStatus =
            add "host.status" (field "status" hostStatusSnapshot) HostReply.HostStatus

        let writeDeleted =
            add "session.delete" (pair (J.req "session_id" identity) (J.req "deleted_count" J.int)) HostReply.Deleted

        fun (id, payload) ->
            match payload with
            | HostReply.History(session, items) -> writeHistory (id, (session, items))
            | HostReply.Settings items -> writeSettings (id, items)
            | HostReply.AvailableModels items -> writeAvailableModels (id, items)
            | HostReply.Accepted(kind, session, input, sequence) ->
                let write =
                    match kind with
                    | AdmissionKind.Message -> writeMessage
                    | AdmissionKind.Control -> writeControl
                    | AdmissionKind.Answer -> writeAnswer

                write (id, (session, input, sequence))
            | HostReply.Quitting -> writeQuitting (id, ())
            | HostReply.SessionDetail detail -> writeDetail (id, detail)
            | HostReply.Sessions items -> writeSessions (id, items)
            | HostReply.Capabilities items -> writeCapabilities (id, items)
            | HostReply.Renamed session -> writeRenamed (id, session)
            | HostReply.Profile items -> writeProfile (id, items)
            | HostReply.Worktree worktree -> writeWorktree (id, worktree)
            | HostReply.GroupPreset items -> writeGroupPreset (id, items)
            | HostReply.Group items -> writeGroup (id, items)
            | HostReply.Subscribed sessionId -> writeSubscribed (id, sessionId)
            | HostReply.Btw(session, answer) -> writeBtw (id, (session, answer))
            | HostReply.HostStatus status -> writeHostStatus (id, status)
            | HostReply.Deleted(sessionId, deletedCount) -> writeDeleted (id, (sessionId, deletedCount)))

let server =
    let discriminate e =
        match StrictJson.tryTextProperty "type" e with
        | Some "event" when StrictJson.tryTextProperty "event" e = Some "session.error" -> Some "session.error"
        | Some "reply" ->
            Some(
                if (StrictJson.tryProperty "error" e).IsSome then
                    "error"
                else
                    "result"
            )
        | Some "event" when StrictJson.tryTextProperty "event" e = Some "host.error" -> Some "host.error"
        | Some "event" -> Some "event"
        | _ -> None

    variants [ "type" ] discriminate (fun cases ->
        let writeResult = register cases "result" ServerFrame.Reply reply
        let writePushed = register cases "event" ServerFrame.Event event

        let problem owner (code, text) =
            ServerFrame.Problem
                {
                    owner = owner
                    code = code
                    text = text
                }

        let errorData =
            pair (J.req "code" problemCode) (J.req "text" J.string) |> J.objectCodec

        let writeRejected =
            correlated "reply"
            |> J.req "error" errorData snd
            |> J.objectCodec
            |> register cases "error" (fun (id, error) -> problem (ProblemOwner.Request id) error)

        let writeFailure =
            eventCase cases "host.error" errorData (problem ProblemOwner.Host)

        let writeSessionFailure =
            let data =
                triple (J.req "session" identity) (J.req "code" problemCode) (J.req "text" J.string)
                |> J.objectCodec

            eventCase cases "session.error" data (fun (session, code, text) ->
                problem (ProblemOwner.Session session) (code, text))

        function
        | ServerFrame.Reply(id, payload) -> writeResult (id, payload)
        | ServerFrame.Event e -> writePushed e
        | ServerFrame.Problem p ->
            match p.owner with
            | ProblemOwner.Request id -> writeRejected (id, (p.code, p.text))
            | ProblemOwner.Session session -> writeSessionFailure (session, p.code, p.text)
            | ProblemOwner.Host -> writeFailure (p.code, p.text))
