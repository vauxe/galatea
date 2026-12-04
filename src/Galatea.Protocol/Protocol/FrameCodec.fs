module internal Galatea.Protocol.FrameCodec

open System.Text.Json
open Galatea.App.Common
open ProtocolCodecs

module J = JsonCodec

let private objectField key (element: JsonElement) =
    if element.ValueKind <> JsonValueKind.Object then
        None
    else
        match StrictJson.uniqueProperty key element with
        | Ok(ValueSome value) -> Some value
        | _ -> None

let private textField key =
    objectField key >> Option.bind StrictJson.text

let private envelope family fields =
    fields |> J.literalField "v" 2 J.int |> J.literalField "type" family J.string


let private requestCase name args inject =
    J.record (fun id args -> id, args)
    |> envelope "request"
    |> J.req "id" identity fst
    |> J.literalField "op" name J.string
    |> J.req "args" args snd
    |> J.objectCodec
    |> J.variant name inject

let private eventCase name data inject =
    J.record id
    |> envelope "event"
    |> J.literalField "event" name J.string
    |> J.req "data" data id
    |> J.objectCodec
    |> J.variant name inject

let private replyCase name result inject =
    J.record (fun id args -> id, args)
    |> envelope "reply"
    |> J.req "id" identity fst
    |> J.req "result" result snd
    |> J.objectCodec
    |> J.variant name inject


let request: J.Codec<Request> =
    let answerFields =
        J.record (fun session question text -> (session, question, text))
        |> J.req "session" identity (fun (session, _, _) -> session)
        |> J.req "question" identity (fun (_, question, _) -> question)
        |> J.req "text" (boundedNonblank (int ClientLimits.maxMessageUtf8Bytes)) (fun (_, _, text) -> text)

    let answerCase, writeAnswer =
        requestCase "session.answer" (answerFields |> J.objectCodec) (fun (id, (session, question, text)) ->
            Request.Answer(id, session, question, text))

    let quitAgentFields = J.record ()

    let quitAgentCase, writeQuitAgent =
        requestCase "host.quit" (quitAgentFields |> J.objectCodec) (fun (id, ()) -> Request.QuitAgent id)

    let messageFields =
        J.record (fun text attachments context_only require_idle idle_overrides target ->
            (text, attachments, context_only, require_idle, idle_overrides, target))
        |> J.req "text" (J.utf8String (int ClientLimits.maxMessageUtf8Bytes)) (fun (text, _, _, _, _, _) -> text)
        |> J.req "attachments" (J.list J.string) (fun (_, attachments, _, _, _, _) -> attachments)
        |> J.req "context_only" J.bool (fun (_, _, context_only, _, _, _) -> context_only)
        |> J.opt "require_idle" J.bool (fun (_, _, _, require_idle, _, _) -> require_idle)
        |> J.opt "idle_overrides" idleOverrides (fun (_, _, _, _, idle_overrides, _) -> idle_overrides)
        |> J.req "target" messageTarget (fun (_, _, _, _, _, target) -> target)

    let messageCase, writeMessage =
        requestCase
            "session.message"
            (messageFields
             |> J.objectCodec
             |> J.requiresTrue "idle_overrides" "require_idle" (fun (_, _, _, idle, overrides, _) ->
                 Option.isNone overrides || idle = Some true))
            (fun (id, (text, attachments, context_only, require_idle, idle_overrides, target)) ->
                Request.Message
                    {
                        id = id
                        text = text
                        attachments = attachments
                        context_only = context_only
                        require_idle = require_idle
                        idle_overrides = idle_overrides
                        target = target
                    })

    let getSessionCase, writeGetSession =
        requestCase "session.get" (J.record id |> J.req "target" identity id |> J.objectCodec) Request.GetSession

    let sessionsCase, writeSessions =
        requestCase "session.list" sessionsQuery (fun (id, query) -> Request.Sessions(id, query))

    let controlCase, writeControl =
        requestCase "session.control" controlRequest (fun (id, request) -> Request.Control(id, request))

    let settingsCase, writeSettings =
        requestCase "settings" settingsRequest (fun (id, request) -> Request.Settings(id, request))

    let readHistoryCase, writeReadHistory =
        requestCase "session.history" historyRead (fun (id, request) -> Request.ReadHistory(id, request))

    let renameCase, writeRename =
        requestCase "session.rename" renameRequest (fun (id, request) -> Request.Rename(id, request))

    let profileCase, writeProfile =
        requestCase "profile" profileRequest (fun (id, request) -> Request.Profile(id, request))

    let worktreeCase, writeWorktree =
        requestCase "worktree" worktreeRequest (fun (id, request) -> Request.Worktree(id, request))

    let groupPresetCase, writeGroupPreset =
        requestCase "group.preset" groupPresetRequest (fun (id, request) -> Request.GroupPreset(id, request))

    let groupCase, writeGroup =
        requestCase "group" groupRequest (fun (id, request) -> Request.Group(id, request))

    let subscribeFields =
        J.record (fun target canonical -> target, canonical)
        |> J.opt "session_id" identity fst
        |> J.opt "canonical_id" identity snd
        |> J.objectCodec
        |> J.exclusiveFields "session_id" "canonical_id" (fun (target, canonical) -> target.IsSome && canonical.IsSome)

    let subscribeCase, writeSubscribe =
        requestCase "session.subscribe" subscribeFields (fun (id, (target, canonical)) ->
            match canonical with
            | Some session -> Request.SubscribeSession(id, session)
            | None -> Request.Subscribe(id, target))

    let hostStatusFields = J.record ()

    let hostStatusCase, writeHostStatus =
        requestCase "host.status" (hostStatusFields |> J.objectCodec) (fun (id, ()) -> Request.HostStatus id)

    let deleteSessionFields =
        J.record (fun session_id force -> (session_id, force))
        |> J.req "session_id" identity (fun (session_id, _) -> session_id)
        |> J.req "force" J.bool (fun (_, force) -> force)

    let deleteSessionCase, writeDeleteSession =
        requestCase "session.delete" (deleteSessionFields |> J.objectCodec) (fun (id, (session_id, force)) ->
            Request.DeleteSession(id, session_id, force))

    let btwFields =
        J.record (fun session_id question -> (session_id, question))
        |> J.req "session_id" identity (fun (session_id, _) -> session_id)
        |> J.req "question" (boundedNonblank ClientLimits.maxQuestionUtf8Bytes) (fun (_, question) -> question)

    let btwCase, writeBtw =
        requestCase "session.btw" (btwFields |> J.objectCodec) (fun (id, (session_id, question)) ->
            Request.Btw(id, session_id, question))

    J.variants
        [ "op" ]
        (textField "op")
        [
            getSessionCase
            answerCase
            quitAgentCase
            messageCase
            sessionsCase
            controlCase
            settingsCase
            readHistoryCase
            renameCase
            profileCase
            worktreeCase
            groupPresetCase
            groupCase
            subscribeCase
            hostStatusCase
            deleteSessionCase
            btwCase
        ]
        (function
         | Request.Answer(id, session, question, text) -> writeAnswer (id, (session, question, text))
         | Request.QuitAgent id -> writeQuitAgent (id, ())
         | Request.Message m ->
             writeMessage (m.id, (m.text, m.attachments, m.context_only, m.require_idle, m.idle_overrides, m.target))
         | Request.GetSession(id, target) -> writeGetSession (id, target)
         | Request.Sessions(id, query) -> writeSessions (id, query)
         | Request.Control(id, request) -> writeControl (id, request)
         | Request.Settings(id, request) -> writeSettings (id, request)
         | Request.ReadHistory(id, request) -> writeReadHistory (id, request)
         | Request.Rename(id, request) -> writeRename (id, request)
         | Request.Profile(id, request) -> writeProfile (id, request)
         | Request.Worktree(id, request) -> writeWorktree (id, request)
         | Request.GroupPreset(id, request) -> writeGroupPreset (id, request)
         | Request.Group(id, request) -> writeGroup (id, request)
         | Request.Subscribe(id, session_id) -> writeSubscribe (id, (session_id, None))
         | Request.SubscribeSession(id, session) -> writeSubscribe (id, (None, Some session))
         | Request.HostStatus id -> writeHostStatus (id, ())
         | Request.DeleteSession(id, session_id, force) -> writeDeleteSession (id, (session_id, force))
         | Request.Btw(id, session_id, question) -> writeBtw (id, (session_id, question)))

let event: J.Codec<HostEvent> =
    let summaryCase, writeSummary =
        eventCase "session.updated" sessionListEntry HostEvent.SummaryUpdated

    let removeCase, writeRemove =
        eventCase
            "session.removed"
            (J.record id |> J.req "session_id" identity id |> J.objectCodec)
            HostEvent.SessionRemoved

    let hostCase, writeHost = eventCase "host.hello" hostSnapshot HostEvent.Host

    let sessionCase, writeSession =
        eventCase "session.detail" sessionDetail HostEvent.Session

    let messageCase, writeMessage =
        eventCase "session.message" messageSnapshot HostEvent.Message

    let taskCase, writeTask = eventCase "session.task" taskSnapshot HostEvent.Task

    let deltaFields =
        J.record (fun session after reasoning text -> (session, after, reasoning, text))
        |> J.req "session" identity (fun (session, _, _, _) -> session)
        |> J.opt "after" J.string (fun (_, after, _, _) -> after)
        |> J.req "reasoning" J.bool (fun (_, _, reasoning, _) -> reasoning)
        |> J.req "text" J.string (fun (_, _, _, text) -> text)

    let deltaCase, writeDelta =
        eventCase "session.delta" (deltaFields |> J.objectCodec) HostEvent.Delta

    let turnFinishedFields =
        J.record (fun session input -> (session, input))
        |> J.req "session" identity (fun (session, _) -> session)
        |> J.req "input" identity (fun (_, input) -> input)

    let turnFinishedCase, writeTurnFinished =
        eventCase "turn_finished" (turnFinishedFields |> J.objectCodec) HostEvent.TurnFinished

    let startupNoticeFields =
        J.record (fun instance index text -> (instance, index, text))
        |> J.req "instance" J.string (fun (instance, _, _) -> instance)
        |> J.req "index" J.int (fun (_, index, _) -> index)
        |> J.req "text" J.string (fun (_, _, text) -> text)

    let startupNoticeCase, writeStartupNotice =
        eventCase "host.notice" (startupNoticeFields |> J.objectCodec) HostEvent.StartupNotice

    let stoppingCase, writeStopping =
        eventCase "host.stopping" (J.record () |> J.objectCodec) (fun () -> HostEvent.Stopping)

    let toolCatalogChangedFields = J.record ()

    let toolCatalogChangedCase, writeToolCatalogChanged =
        eventCase "tools.changed" (toolCatalogChangedFields |> J.objectCodec) (fun () -> HostEvent.ToolCatalogChanged)

    let groupUpdatedCase, writeGroupUpdated =
        eventCase "group.updated" groupSnapshot HostEvent.GroupUpdated

    let groupDeletedFields =
        J.record (fun group_id -> group_id) |> J.req "group_id" identity id

    let groupDeletedCase, writeGroupDeleted =
        eventCase "group.deleted" (groupDeletedFields |> J.objectCodec) HostEvent.GroupDeleted

    let groupMessageFields =
        J.record (fun group_id session_id handle message -> (group_id, session_id, handle, message))
        |> J.req "group_id" identity (fun (group_id, _, _, _) -> group_id)
        |> J.opt "session_id" identity (fun (_, session_id, _, _) -> session_id)
        |> J.req "handle" J.string (fun (_, _, handle, _) -> handle)
        |> J.req "message" groupMessage (fun (_, _, _, message) -> message)

    let groupMessageCase, writeGroupMessage =
        eventCase "group.message" (groupMessageFields |> J.objectCodec) HostEvent.GroupMessage

    let groupDeltaFields =
        J.record (fun group_id session_id handle text -> (group_id, session_id, handle, text))
        |> J.req "group_id" identity (fun (group_id, _, _, _) -> group_id)
        |> J.req "session_id" identity (fun (_, session_id, _, _) -> session_id)
        |> J.req "handle" J.string (fun (_, _, handle, _) -> handle)
        |> J.req "text" J.string (fun (_, _, _, text) -> text)

    let groupDeltaCase, writeGroupDelta =
        eventCase "group.delta" (groupDeltaFields |> J.objectCodec) HostEvent.GroupDelta

    J.variants
        [ "event" ]
        (textField "event")
        [
            summaryCase
            removeCase
            hostCase
            sessionCase
            messageCase
            taskCase
            deltaCase
            turnFinishedCase
            startupNoticeCase
            toolCatalogChangedCase
            stoppingCase
            groupUpdatedCase
            groupDeletedCase
            groupMessageCase
            groupDeltaCase
        ]
        (function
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
         | HostEvent.GroupDeleted group_id -> writeGroupDeleted group_id
         | HostEvent.GroupMessage(group_id, session_id, handle, message) ->
             writeGroupMessage (group_id, session_id, handle, message)
         | HostEvent.GroupDelta(group_id, session_id, handle, text) ->
             writeGroupDelta (group_id, session_id, handle, text))

let reply: J.Codec<HostReply> =
    let historyFields =
        J.record (fun session items -> session, items)
        |> J.req "session" identity fst
        |> J.req "items" historyReply snd

    let historyCase, writeHistory =
        replyCase
            "session.history"
            (historyFields |> J.literalField "op" "session.history" J.string |> J.objectCodec)
            (fun (id, (session, items)) -> HostReply.History(id, session, items))

    let settingsFields =
        J.record (fun items -> items) |> J.req "items" settingsSnapshot id

    let settingsCase, writeSettings =
        replyCase
            "settings"
            (settingsFields |> J.literalField "op" "settings" J.string |> J.objectCodec)
            (fun (id, items) -> HostReply.Settings(id, items))

    let availableModelsFields =
        J.record (fun items -> items) |> J.req "items" availableModelsReply id

    let availableModelsCase, writeAvailableModels =
        replyCase
            "settings.available_models"
            (availableModelsFields
             |> J.literalField "op" "settings.available_models" J.string
             |> J.objectCodec)
            (fun (id, items) -> HostReply.AvailableModels(id, items))

    let acceptedFields inputCodec =
        J.record (fun session input sequence -> (session, input, sequence))
        |> J.req "session" identity (fun (session, _, _) -> session)
        |> J.req "input" inputCodec (fun (_, input, _) -> input)
        |> J.req "sequence" J.int64 (fun (_, _, sequence) -> sequence)

    let admission op kind =
        replyCase
            op
            (acceptedFields (
                if kind = AdmissionKind.Message then
                    recordIdentity
                else
                    J.string
             )
             |> J.literalField "op" op J.string
             |> J.objectCodec)
            (fun (id, (session, input, sequence)) -> HostReply.Accepted(kind, id, session, input, sequence))

    let messageCase, writeMessage = admission "session.message" AdmissionKind.Message
    let controlCase, writeControl = admission "session.control" AdmissionKind.Control
    let answerCase, writeAnswer = admission "session.answer" AdmissionKind.Answer
    let quittingFields = J.record ()

    let quittingCase, writeQuitting =
        replyCase
            "host.quit"
            (quittingFields |> J.literalField "op" "host.quit" J.string |> J.objectCodec)
            (fun (id, ()) -> HostReply.Quitting id)

    let detailCase, writeDetail =
        let payload =
            J.record id
            |> J.literalField "op" "session.get" J.string
            |> J.req "detail" sessionDetail id
            |> J.objectCodec

        replyCase "session.get" payload HostReply.SessionDetail

    let sessionsFields = J.record (fun items -> items) |> J.req "items" sessionPage id

    let sessionsCase, writeSessions =
        replyCase
            "session.list"
            (sessionsFields |> J.literalField "op" "session.list" J.string |> J.objectCodec)
            (fun (id, items) -> HostReply.Sessions(id, items))

    let capabilitiesFields =
        J.record (fun items -> items) |> J.req "items" capabilityPage id

    let capabilitiesCase, writeCapabilities =
        replyCase
            "settings.capabilities"
            (capabilitiesFields
             |> J.literalField "op" "settings.capabilities" J.string
             |> J.objectCodec)
            (fun (id, items) -> HostReply.Capabilities(id, items))

    let renamedFields = J.record (fun session -> session) |> J.req "session" identity id

    let renamedCase, writeRenamed =
        replyCase
            "session.rename"
            (renamedFields |> J.literalField "op" "session.rename" J.string |> J.objectCodec)
            (fun (id, session) -> HostReply.Renamed(id, session))

    let profileFields = J.record (fun items -> items) |> J.req "items" profileReply id

    let profileCase, writeProfile =
        replyCase
            "profile"
            (profileFields |> J.literalField "op" "profile" J.string |> J.objectCodec)
            (fun (id, items) -> HostReply.Profile(id, items))

    let worktreeFields =
        J.record (fun worktree -> worktree) |> J.req "worktree" worktreeReply id

    let worktreeCase, writeWorktree =
        replyCase
            "worktree"
            (worktreeFields |> J.literalField "op" "worktree" J.string |> J.objectCodec)
            (fun (id, worktree) -> HostReply.Worktree(id, worktree))

    let groupPresetFields =
        J.record (fun items -> items) |> J.req "items" groupPresetReply id

    let groupPresetCase, writeGroupPreset =
        replyCase
            "group.preset"
            (groupPresetFields
             |> J.literalField "op" "group.preset" J.string
             |> J.objectCodec)
            (fun (id, items) -> HostReply.GroupPreset(id, items))

    let groupFields = J.record (fun items -> items) |> J.req "items" groupReply id

    let groupCase, writeGroup =
        replyCase "group" (groupFields |> J.literalField "op" "group" J.string |> J.objectCodec) (fun (id, items) ->
            HostReply.Group(id, items))

    let subscribedFields =
        J.record (fun session_id -> session_id) |> J.opt "session_id" identity id

    let subscribedCase, writeSubscribed =
        replyCase
            "session.subscribe"
            (subscribedFields
             |> J.literalField "op" "session.subscribe" J.string
             |> J.objectCodec)
            (fun (id, session_id) -> HostReply.Subscribed(id, session_id))

    let btwFields =
        J.record (fun session answer -> (session, answer))
        |> J.req "session" identity (fun (session, _) -> session)
        |> J.req "answer" J.string (fun (_, answer) -> answer)

    let btwCase, writeBtw =
        replyCase
            "session.btw"
            (btwFields |> J.literalField "op" "session.btw" J.string |> J.objectCodec)
            (fun (id, (session, answer)) -> HostReply.Btw(id, session, answer))

    let hostStatusFields =
        J.record (fun status -> status) |> J.req "status" hostStatusSnapshot id

    let hostStatusCase, writeHostStatus =
        replyCase
            "host.status"
            (hostStatusFields |> J.literalField "op" "host.status" J.string |> J.objectCodec)
            (fun (id, status) -> HostReply.HostStatus(id, status))

    let deletedFields =
        J.record (fun session_id deleted_count -> (session_id, deleted_count))
        |> J.req "session_id" identity (fun (session_id, _) -> session_id)
        |> J.req "deleted_count" J.int (fun (_, deleted_count) -> deleted_count)

    let deletedCase, writeDeleted =
        replyCase
            "session.delete"
            (deletedFields |> J.literalField "op" "session.delete" J.string |> J.objectCodec)
            (fun (id, (session_id, deleted_count)) -> HostReply.Deleted(id, session_id, deleted_count))

    J.variants
        [ "result"; "op" ]
        (objectField "result" >> Option.bind (textField "op"))
        [
            detailCase
            historyCase
            settingsCase
            availableModelsCase
            messageCase
            controlCase
            answerCase
            quittingCase
            sessionsCase
            capabilitiesCase
            renamedCase
            profileCase
            worktreeCase
            groupPresetCase
            groupCase
            subscribedCase
            btwCase
            hostStatusCase
            deletedCase
        ]
        (function
         | HostReply.History(id, session, items) -> writeHistory (id, (session, items))
         | HostReply.Settings(id, items) -> writeSettings (id, items)
         | HostReply.AvailableModels(id, items) -> writeAvailableModels (id, items)
         | HostReply.Accepted(kind, id, session, input, sequence) ->
             let write =
                 match kind with
                 | AdmissionKind.Message -> writeMessage
                 | AdmissionKind.Control -> writeControl
                 | AdmissionKind.Answer -> writeAnswer

             write (id, (session, input, sequence))
         | HostReply.Quitting id -> writeQuitting (id, ())
         | HostReply.SessionDetail(id, detail) -> writeDetail (id, detail)
         | HostReply.Sessions(id, items) -> writeSessions (id, items)
         | HostReply.Capabilities(id, items) -> writeCapabilities (id, items)
         | HostReply.Renamed(id, session) -> writeRenamed (id, session)
         | HostReply.Profile(id, items) -> writeProfile (id, items)
         | HostReply.Worktree(id, worktree) -> writeWorktree (id, worktree)
         | HostReply.GroupPreset(id, items) -> writeGroupPreset (id, items)
         | HostReply.Group(id, items) -> writeGroup (id, items)
         | HostReply.Subscribed(id, session_id) -> writeSubscribed (id, session_id)
         | HostReply.Btw(id, session, answer) -> writeBtw (id, (session, answer))
         | HostReply.HostStatus(id, status) -> writeHostStatus (id, status)
         | HostReply.Deleted(id, session_id, deleted_count) -> writeDeleted (id, (session_id, deleted_count)))


let private errorData =
    J.record (fun code text -> code, text)
    |> J.req "code" problemCode fst
    |> J.req "text" J.string snd
    |> J.objectCodec

let server =
    let result, writeResult = J.variant "result" ServerFrame.Reply reply
    let pushed, writePushed = J.variant "event" ServerFrame.Event event

    let problem owner (code, text) =
        ServerFrame.Problem
            {
                owner = owner
                code = code
                text = text
            }

    let rejected, writeRejected =
        J.record (fun id error -> id, error)
        |> envelope "reply"
        |> J.req "id" identity fst
        |> J.req "error" errorData snd
        |> J.objectCodec
        |> J.variant "error" (fun (id, error) -> problem (ProblemOwner.Request id) error)

    let failure, writeFailure =
        eventCase "host.error" errorData (problem ProblemOwner.Host)

    let sessionFailure, writeSessionFailure =
        let data =
            J.record (fun session code text -> session, code, text)
            |> J.req "session" identity (fun (session, _, _) -> session)
            |> J.req "code" problemCode (fun (_, code, _) -> code)
            |> J.req "text" J.string (fun (_, _, text) -> text)
            |> J.objectCodec

        eventCase "session.error" data (fun (session, code, text) ->
            ServerFrame.Problem
                {
                    owner = ProblemOwner.Session session
                    code = code
                    text = text
                })

    let discriminate e =
        match textField "type" e with
        | Some "event" when textField "event" e = Some "session.error" -> Some "session.error"
        | Some "reply" -> Some(if (objectField "error" e).IsSome then "error" else "result")
        | Some "event" when textField "event" e = Some "host.error" -> Some "host.error"
        | Some "event" -> Some "event"
        | _ -> None

    J.variants [ "type" ] discriminate [ result; pushed; rejected; failure; sessionFailure ] (function
        | ServerFrame.Reply r -> writeResult r
        | ServerFrame.Event e -> writePushed e
        | ServerFrame.Problem p ->
            match p.owner with
            | ProblemOwner.Request id -> writeRejected (id, (p.code, p.text))
            | ProblemOwner.Session session -> writeSessionFailure (session, p.code, p.text)
            | ProblemOwner.Host -> writeFailure (p.code, p.text))

let frame =
    let inbound, writeInbound = J.variant "request" Choice1Of2 request
    let outbound, writeOutbound = J.variant "server" Choice2Of2 server

    let discriminate e =
        match textField "type" e with
        | Some "request" -> Some "request"
        | Some("reply" | "event") -> Some "server"
        | _ -> None

    J.variants [ "type" ] discriminate [ inbound; outbound ] (function
        | Choice1Of2 r -> writeInbound r
        | Choice2Of2 s -> writeOutbound s)
