namespace Galatea.App.Backend

open System
open System.Collections.Generic
open System.IO
open System.Security.Cryptography
open System.Threading
open System.Threading.Tasks
open Microsoft.Data.Sqlite
open Galatea.Agent
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow
open Galatea.Protocol

type internal MemberStatus =
    { state: SessionRunState
      question: QuestionSnapshot option }

type internal ChannelMemberDriver =
    { send: string -> string -> string -> Result<unit, IsolatedSendError>
      admission: string -> Result<unit, IsolatedSendError>
      wakeOrdinary: string -> unit
      status: string -> MemberStatus option
      isolatedInput: string -> string option
      head: string -> string option
      attached: string -> string -> bool }

type internal PreparedRoomMember =
    | ExistingMember of RoomMember
    | NewSession of RoomMember * create: (unit -> Result<unit, string>) * publish: (unit -> unit)

    member this.memberInfo =
        match this with
        | ExistingMember member_
        | NewSession(member_, _, _) -> member_

[<RequireQualifiedAccess>]
type internal ChannelMemberEvent =
    | Input of receipt: string
    | Assistant of message: string * finalText: string option
    | Notice
    | Delta of text: string
    | TaskChanged
    | StateChanged

type private ActiveRoomDelivery =
    { delivery: RoomDelivery
      memberInfo: RoomMember }

type private PendingTurn =
    | AwaitingInput
    | FailedBeforeInput

type private RoomPosting =
    | NotPosted
    | PostedElsewhere
    | PostedInRoom

type private TurnAssistant =
    { message: string
      posting: RoomPosting }

type private AttachedTurn =
    | AwaitingAssistant
    | AssistantReply of TurnAssistant * finalText: string option
    | Failed of TurnAssistant option

    member this.Assistant =
        match this with
        | AwaitingAssistant -> None
        | AssistantReply(assistant, _) -> Some assistant
        | Failed assistant -> assistant

    member this.HasPosted =
        match this with
        | AssistantReply({ posting = PostedElsewhere | PostedInRoom }, _)
        | Failed(Some { posting = PostedElsewhere | PostedInRoom }) -> true
        | _ -> false

    member this.MapAssistant(update) =
        match this with
        | AwaitingAssistant -> AwaitingAssistant
        | AssistantReply(assistant, text) -> AssistantReply(update assistant, text)
        | Failed assistant -> Failed(Option.map update assistant)

    member this.WithAssistant(assistant, text) =
        match this with
        | Failed _ -> Failed(Some assistant)
        | AwaitingAssistant
        | AssistantReply _ -> AssistantReply(assistant, text)

type private RoomTurn =
    | PendingAttach of ActiveRoomDelivery * through: int64 * PendingTurn
    | Attached of ActiveRoomDelivery * AttachedTurn

    member this.Delivery =
        match this with
        | PendingAttach(active, _, _)
        | Attached(active, _) -> active.delivery

module internal RoomCreation =
    let rollback (store: ChannelStore) discard sessions =
        let failures =
            sessions
            |> List.choose (fun id ->
                try
                    discard id
                    None
                with
                | :? IOException
                | :? UnauthorizedAccessException
                | :? SqliteException as failure -> Some failure)

        match failures with
        | [] -> store.ClearStaged sessions
        | _ -> raise (AggregateException("Could not clean all Sessions staged for the room.", failures))

type internal ChannelRouter
    (store: ChannelStore, driver: ChannelMemberDriver, publish: Notification -> unit, failed: exn -> unit) =
    let gate = obj ()
    let signal = new SemaphoreSlim(0, 1)
    let shutdown = new CancellationTokenSource()
    let turns = Dictionary<string, RoomTurn>()
    let directRelays = Dictionary<string, RoomRelay>()
    let relayRemaining = Dictionary<string, int>()
    let mutable creating: TaskCompletionSource<unit> option = None

    let newId () = Guid.NewGuid().ToString("N")
    let newRelay () = { id = newId (); remaining = 6 }

    let pulse () =
        if signal.CurrentCount = 0 then
            signal.Release() |> ignore

    let get room =
        store.Get room |> ofOption "Room is unavailable."

    let enabled (room: RoomSnapshot) =
        check (not room.archived) "The room is archived."

    let openSession session =
        match driver.admission session with
        | Error(IsolatedSendError.Unavailable _) -> false
        | _ -> true

    let eligible (m: RoomMember) = not m.muted && openSession m.session_id

    let ownedTurn room session =
        match turns.TryGetValue session with
        | true, Attached(active, _) when
            active.delivery.roomId = room
            && driver.isolatedInput session = Some active.delivery.inputId
            ->
            Some active
        | _ -> None

    let previewQuestion (question: QuestionSnapshot) =
        // JSON escaping can expand a UTF-8 byte to six bytes. Keep room previews small even at that rate.
        let prefix = UnicodeText.prefixUtf8Bytes 4_096L question.text

        if prefix.Length = question.text.Length then
            question
        else
            { question with
                text = prefix + "\n[…] See the Session for the full question." }

    let snapshot (room: RoomSnapshot) =
        { room with
            members =
                room.members
                |> List.map (fun member_ ->
                    let status = driver.status member_.session_id

                    let active =
                        ownedTurn room.room_id member_.session_id
                        |> Option.exists (fun turn -> turn.delivery.memberId = member_.member_id)

                    { member_ with
                        state = status |> Option.map _.state
                        turn_active = if active then Some true else None
                        question =
                            if active then
                                status |> Option.bind _.question |> Option.map previewQuestion
                            else
                                None }) }

    let publishRoom room =
        store.Get room |> Option.iter (snapshot >> Notification.RoomUpdated >> publish)

    let emit (message: RoomMessage) =
        publish (Notification.RoomMessage(message.room_id, message.session_id, message.handle, message))

    let request (id: string) (request: RoomRequest) : ClientRequest =
        let digest =
            HostJson.serializeToUtf8Bytes request
            |> SHA256.HashData
            |> Convert.ToHexStringLower

        { id = id; digest = digest }

    let plan (room: RoomSnapshot) content delivery =
        let serial = room.mode = RoomMode.Banter

        let members =
            match delivery with
            | DeliveryIntent.NoteOnly -> []
            | DeliveryIntent.Auto when serial ->
                ChannelRouting.sequential room.members eligible (store.LastSpeaker room.room_id) content
            | DeliveryIntent.Auto -> ChannelRouting.mentioned (List.filter eligible room.members) content

        { members = members
          serial = serial
          relay = newRelay () }

    let revokeReceipt (session, inputId) =
        match turns.TryGetValue session with
        | true, turn when turn.Delivery.inputId = inputId -> turns.Remove session |> ignore
        | _ -> ()

    let settleStored delivery outcome =
        let message, revoked = store.Settle(delivery, outcome)
        List.iter revokeReceipt revoked
        message

    let settleDelivery delivery outcome =
        settleStored delivery outcome |> Option.iter emit
        pulse ()

    let exchanging room =
        store.HasActiveDeliveries room
        || (turns.Values |> Seq.exists (fun turn -> turn.Delivery.roomId = room))

    let finish (turn: RoomTurn) =
        let delivery = turn.Delivery
        turns.Remove delivery.sessionId |> ignore

        let outcome =
            match turn with
            | PendingAttach _
            | Attached(_, Failed _) -> RoomTurnOutcome.Cancelled
            | Attached(_, AssistantReply({ posting = PostedInRoom }, _)) -> RoomTurnOutcome.Posted
            | Attached(active,
                       AssistantReply({ posting = NotPosted
                                        message = message },
                                      Some text)) when not (String.IsNullOrWhiteSpace text) ->
                RoomTurnOutcome.Replied(active.memberInfo, ChannelRouting.truncateReply delivery.sessionId message text)
            | Attached _ -> RoomTurnOutcome.Cancelled

        settleDelivery delivery outcome
        publishRoom delivery.roomId

    let settle session =
        match turns.TryGetValue session with
        | true, turn when driver.isolatedInput session <> Some turn.Delivery.inputId ->
            match turn with
            | PendingAttach(active, _, AwaitingInput) when openSession session ->
                store.SetDispatch(active.delivery.inputId, None)
                turns.Remove session |> ignore
                publishRoom active.delivery.roomId
            | _ -> finish turn
        | _ -> ()

    let target (delivery: RoomDelivery) =
        store.Get delivery.roomId
        |> Option.filter (fun room -> not room.archived)
        |> Option.bind (fun room ->
            ChannelRouting.findMember delivery.memberId room
            |> Option.filter (fun m -> not m.muted)
            |> Option.map (fun m -> room, m))

    let dispatch (delivery: RoomDelivery) =
        match target delivery with
        | Some(room, member_) when not (turns.ContainsKey delivery.sessionId) ->
            match driver.admission delivery.sessionId with
            | Ok() ->
                let timeline =
                    store.Unread(room.room_id, member_.member_id, ChannelRouting.maximumWakeMessages + 1)

                let input = ChannelRouting.input room member_ timeline
                store.SetDispatch(delivery.inputId, Some room.latest_seq)

                match driver.send delivery.sessionId delivery.inputId input with
                | Ok() ->
                    let active =
                        { delivery =
                            { delivery with
                                state = RoomDeliveryState.Dispatched room.latest_seq }
                          memberInfo = member_ }

                    turns.Add(delivery.sessionId, PendingAttach(active, room.latest_seq, AwaitingInput))
                    publishRoom room.room_id
                | Error(IsolatedSendError.Busy | IsolatedSendError.OrdinaryQueued) ->
                    store.SetDispatch(delivery.inputId, None)
                | Error(IsolatedSendError.Unavailable _) ->
                    settleDelivery delivery RoomTurnOutcome.Cancelled
                    publishRoom room.room_id
            | Error IsolatedSendError.Busy -> ()
            | Error IsolatedSendError.OrdinaryQueued -> driver.wakeOrdinary delivery.sessionId
            | Error(IsolatedSendError.Unavailable _) ->
                settleDelivery delivery RoomTurnOutcome.Cancelled
                publishRoom room.room_id
        | Some _ -> ()
        | None ->
            settleDelivery delivery RoomTurnOutcome.Cancelled
            publishRoom delivery.roomId

    let pump () =
        let active = store.ActiveDeliveries()

        let banterRooms = HashSet<string>()
        let sessions = HashSet<string>(turns.Keys)

        for delivery in active do
            match delivery.state with
            | RoomDeliveryState.Dispatched _ when delivery.batchId.IsSome -> banterRooms.Add delivery.roomId |> ignore
            | _ -> ()

        for delivery in active do
            if
                delivery.state = RoomDeliveryState.Pending
                && store.HasDelivery delivery.inputId
                && (delivery.batchId.IsNone || banterRooms.Add delivery.roomId)
                && sessions.Add delivery.sessionId
            then
                dispatch delivery

        let used =
            [ yield! active |> List.map _.relayId
              yield! directRelays.Values |> Seq.map _.id
              yield! turns.Values |> Seq.map (fun turn -> turn.Delivery.relayId) ]
            |> Set.ofList

        for id in relayRemaining.Keys |> Seq.toArray do
            if not (used.Contains id) then
                relayRemaining.Remove id |> ignore

    let worker =
        task {
            try
                while not shutdown.IsCancellationRequested do
                    do! signal.WaitAsync(shutdown.Token)

                    lock gate (fun () ->
                        if not shutdown.IsCancellationRequested then
                            pump ())
            with
            | :? OperationCanceledException when shutdown.IsCancellationRequested -> ()
            // boundary: A failed delivery worker must stop its owning host so persisted work can recover.
            | failure -> failed failure
        }

    let clearSession session deleteBinding =
        match turns.TryGetValue session with
        | true, turn ->
            turns.Remove session |> ignore
            settleDelivery turn.Delivery RoomTurnOutcome.Cancelled
            publishRoom turn.Delivery.roomId
        | _ -> ()

        let rooms, revoked = store.RemoveSession(session, deleteBinding)
        List.iter revokeReceipt revoked
        List.iter publishRoom rooms
        directRelays.Remove session |> ignore
        pulse ()

    let createMembers
        room
        existing
        specs
        (prepareMember: RoomMemberSpec -> Result<PreparedRoomMember, string>)
        discard
        commit
        =
        result {
            let! prepared = traverse prepareMember specs
            let members = prepared |> List.map _.memberInfo

            do! ChannelRouting.validateMembers (existing @ members)
            do! check (existing.Length + members.Length <= RoomLimits.maximumMembers) "The room has too many members."

            for member_ in members do
                do! check ((store.SessionRooms member_.session_id).Length < 64) "A Session is already in 64 rooms."

            let owned =
                prepared
                |> List.choose (function
                    | NewSession(member_, create, publish) -> Some(member_.session_id, create, publish)
                    | ExistingMember _ -> None)

            let ids = List.map (fun (id, _, _) -> id) owned
            store.Stage ids
            let mutable completed = false

            try
                let! _ = owned |> traverse (fun (_, create, _) -> create ())

                let! reply =
                    lock gate (fun () ->
                        result {
                            do!
                                check
                                    (members |> List.forall (fun m -> openSession m.session_id))
                                    "A new room member is unavailable."

                            return! commit members ids
                        })

                completed <- true

                for _, _, publish in owned do
                    publish ()

                return
                    lock gate (fun () ->
                        publishRoom room
                        pulse ()
                        RoomReply.Saved(snapshot reply))

            finally
                if not completed then
                    try
                        RoomCreation.rollback store discard ids
                    // boundary: Incomplete rollback makes it unsafe for the service to accept more requests.
                    with failure ->
                        failed failure
                        reraise ()
        }

    member _.Reconcile() =
        lock gate (fun () ->
            for delivery in store.ActiveDeliveries() do
                match delivery.state with
                | RoomDeliveryState.Dispatched through when driver.attached delivery.sessionId delivery.inputId ->
                    store.MarkAttached(delivery.memberId, through)
                    settleStored delivery RoomTurnOutcome.Interrupted |> ignore
                | _ when (target delivery).IsNone -> settleStored delivery RoomTurnOutcome.Cancelled |> ignore
                | RoomDeliveryState.Dispatched _ ->
                    store.SetDispatch(delivery.inputId, None)
                    revokeReceipt (delivery.sessionId, delivery.inputId)
                | RoomDeliveryState.Pending -> ()

            for session in store.MemberSessions() do
                if (driver.status session).IsNone then
                    clearSession session true
                elif not (openSession session) then
                    clearSession session false

            pulse ())

    member _.RemoveSession(session, deleteBinding) =
        lock gate (fun () -> clearSession session deleteBinding)

    member _.OnEvent(session, event) =
        lock gate (fun () ->
            if not shutdown.IsCancellationRequested then
                match turns.TryGetValue session, event with
                | (true, PendingAttach(active, through, pending)), ChannelMemberEvent.Input receipt when
                    receipt = active.delivery.inputId
                    ->
                    store.MarkAttached(active.delivery.memberId, through)

                    let attached =
                        match pending with
                        | AwaitingInput -> AwaitingAssistant
                        | FailedBeforeInput -> Failed None

                    turns[session] <- Attached(active, attached)
                | (true, PendingAttach(active, through, _)), ChannelMemberEvent.Notice ->
                    turns[session] <- PendingAttach(active, through, FailedBeforeInput)
                | (true, Attached(active, turn)), ChannelMemberEvent.Assistant(id, text) ->
                    let posting =
                        turn.Assistant |> Option.map _.posting |> Option.defaultValue NotPosted

                    turns[session] <- Attached(active, turn.WithAssistant({ message = id; posting = posting }, text))
                | (true, Attached(active, turn)), ChannelMemberEvent.Notice ->
                    turns[session] <- Attached(active, Failed turn.Assistant)
                | (true, Attached(active, turn)), ChannelMemberEvent.Delta text when not turn.HasPosted ->
                    let text = UnicodeText.prefixUtf8Bytes RoomLimits.maximumContentBytes text

                    publish (
                        Notification.RoomDelta(
                            active.delivery.roomId,
                            active.memberInfo.member_id,
                            active.memberInfo.handle,
                            text
                        )
                    )
                | _ -> ()

                match event with
                | ChannelMemberEvent.StateChanged ->
                    match driver.status session with
                    | Some { state = SessionRunState.Closed } -> clearSession session false
                    | _ ->
                        settle session
                        store.SessionRooms session |> List.iter publishRoom

                    if Result.isOk (driver.admission session) then
                        directRelays.Remove session |> ignore

                    pulse ()
                | ChannelMemberEvent.Input receipt ->
                    settle session

                    if driver.isolatedInput session <> Some receipt then
                        directRelays.Remove session |> ignore

                    store.SessionRooms session |> List.iter publishRoom
                    pulse ()
                | ChannelMemberEvent.TaskChanged ->
                    store.SessionRooms session |> List.iter publishRoom
                    pulse ()
                | _ -> ())

    member _.Send(session, origin, target, content, targets) =
        lock gate (fun () ->
            result {
                do! check (not shutdown.IsCancellationRequested) "Room routing is stopping."
                do! check (driver.head session = Some origin) "The calling turn is no longer active."
                let! room = ChannelRouting.target target |> Result.bind get
                do! enabled room

                let! sender =
                    ChannelRouting.findSession session room
                    |> Option.filter eligible
                    |> ofOption "An open, unmuted room member is required to post."

                let! members =
                    targets
                    |> traverse (fun target ->
                        ChannelRouting.findMember target room
                        |> Option.orElseWith (fun () ->
                            room.members
                            |> List.tryFind (fun m -> ChannelRouting.sameHandle m.handle target))
                        |> Option.filter eligible
                        |> ofOption ("Room member cannot be woken: " + target))
                    |> Result.map (List.distinctBy _.member_id)

                let input = driver.isolatedInput session

                let turn =
                    match turns.TryGetValue session with
                    | true, Attached(active, turn) when input = Some active.delivery.inputId ->
                        turn.Assistant
                        |> Option.filter (fun assistant -> assistant.message = origin)
                        |> Option.map (fun _ -> active, turn)
                    | _ -> None

                do! check (input.IsNone || turn.IsSome) "The calling turn does not own this room delivery."

                let relay =
                    match turn, directRelays.TryGetValue session with
                    | Some(active, _), _ ->
                        let delivery = active.delivery

                        let remaining =
                            match relayRemaining.TryGetValue delivery.relayId with
                            | true, remaining -> remaining
                            | _ -> delivery.remaining

                        { id = delivery.relayId
                          remaining = remaining }
                    | None, (true, relay) ->
                        match relayRemaining.TryGetValue relay.id with
                        | true, remaining -> { relay with remaining = remaining }
                        | _ -> relay
                    | None, _ -> newRelay ()

                let exhausted = members.Length > relay.remaining

                let remaining =
                    if exhausted then
                        relay.remaining
                    else
                        relay.remaining - members.Length

                let plan =
                    { members = members
                      serial = room.mode = RoomMode.Banter
                      relay = { relay with remaining = remaining } }

                let! message, notice = store.Send(room.room_id, sender, content, plan, exhausted)

                match turn with
                | Some(active, turn) ->
                    let posted assistant =
                        let posting =
                            match active.delivery.roomId = room.room_id, assistant.posting with
                            | true, _
                            | _, PostedInRoom -> PostedInRoom
                            | _ -> PostedElsewhere

                        { assistant with posting = posting }

                    turns[session] <- Attached(active, turn.MapAssistant posted)
                | None -> directRelays[session] <- { relay with remaining = remaining }

                relayRemaining[relay.id] <- remaining

                emit message
                notice |> Option.iter emit
                publishRoom room.room_id
                pulse ()
                return message, not exhausted && not members.IsEmpty
            })

    member _.Read(session, target, after, seqs, limit) =
        lock gate (fun () ->
            result {
                let! room = ChannelRouting.target target |> Result.bind get

                do!
                    check
                        (openSession session && (ChannelRouting.findSession session room).IsSome)
                        "Room membership is required."

                return
                    match seqs with
                    | Some [] -> []
                    | _ -> store.Read(room.room_id, after, defaultArg seqs [], limit)
            })

    member _.Request(id, command, prepareMember, discard) =
        let running () =
            check (not shutdown.IsCancellationRequested) "Room routing is stopping."

        let create run =
            let started =
                lock gate (fun () ->
                    running ()
                    |> Result.map (fun () ->
                        let completion =
                            TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                        creating <- Some completion
                        completion))

            match started with
            | Error reason -> Error reason
            | Ok completion ->
                try
                    run ()
                finally
                    lock gate (fun () ->
                        creating <- None
                        completion.SetResult())

        let respond run =
            lock gate (fun () -> running () |> Result.bind run)

        match command with
        | RoomRequest.Create(title, mode, specs) ->
            create (fun () ->
                result {
                    do! store.CheckCapacity()
                    let room = newId ()

                    return!
                        createMembers room [] specs prepareMember discard (fun members staged ->
                            running ()
                            |> Result.bind (fun () -> store.Create(room, title, mode, members, staged)))
                })
        | RoomRequest.Edit(room, changes) ->
            create (fun () ->
                result {
                    let! row = get room
                    let edited = changes.members |> List.map _.memberId |> Set.ofList
                    let ids = row.members |> List.map _.member_id |> Set.ofList
                    do! check (Set.isSubset edited ids) "Room member is unavailable."

                    let affectsExchange =
                        (changes.mode |> Option.exists ((<>) row.mode))
                        || (changes.archived |> Option.exists ((<>) row.archived))
                        || not changes.additions.IsEmpty
                        || not changes.members.IsEmpty

                    // Removing or muting a member and archiving a room require all deliveries to have settled.
                    let canEdit () =
                        check
                            (not affectsExchange || not (exchanging room))
                            "Finish the active room exchange before changing its pacing or membership."

                    do! lock gate canEdit

                    let removed =
                        changes.members
                        |> List.choose (function
                            | RoomMemberEdit.Remove id -> Some id
                            | _ -> None)
                        |> Set.ofList

                    let existing =
                        row.members
                        |> List.filter (fun member_ -> not (removed.Contains member_.member_id))

                    return!
                        createMembers room existing changes.additions prepareMember discard (fun members staged ->
                            result {
                                do! running ()
                                do! canEdit ()
                                return! store.Edit(room, changes, members, staged)
                            })
                })
        | RoomRequest.List -> respond (fun () -> Ok(RoomReply.Listed(store.List())))
        | RoomRequest.Subscribe room ->
            respond (fun () ->
                traverseOption (get >> Result.map snapshot) room
                |> Result.map RoomReply.Subscribed)
        | RoomRequest.Delete room ->
            respond (fun () ->
                store.Delete room
                |> Result.map (fun () ->
                    let revoked =
                        turns.Values
                        |> Seq.map _.Delivery
                        |> Seq.filter (fun delivery -> delivery.roomId = room)
                        |> Seq.toArray

                    for delivery in revoked do
                        revokeReceipt (delivery.sessionId, delivery.inputId)

                    publish (Notification.RoomDeleted room)
                    pulse ()
                    RoomReply.Deleted room))
        | RoomRequest.Post(room, content, delivery) ->
            respond (fun () ->
                result {
                    let client = request id command
                    let! previous = store.FindPost client

                    match previous with
                    | Some message -> return RoomReply.Posted message
                    | None ->
                        let! row = get room
                        do! enabled row
                        let! message = store.Post(client, room, content, plan row content delivery)
                        emit message
                        publishRoom room
                        pulse ()
                        return RoomReply.Posted message
                })
        | RoomRequest.Continue room ->
            respond (fun () ->
                result {
                    let! row = get room
                    do! enabled row
                    do! check (row.mode = RoomMode.Banter) "Continue requires a Banter room."
                    do! check (not (exchanging room)) "The room is already running or has queued deliveries."
                    let plan = plan row "" DeliveryIntent.Auto
                    do! check (not plan.members.IsEmpty) "There are no open unmuted members."
                    do! store.Continue(room, plan)
                    publishRoom room
                    pulse ()
                    return RoomReply.Continued room
                })
        | RoomRequest.History(room, after) ->
            respond (fun () ->
                get room
                |> Result.map (fun _ ->
                    let limit = RoomLimits.historyPageSize
                    let rows = store.Read(room, after, [], limit + 1)
                    let messages = List.truncate limit rows

                    RoomReply.History
                        { room_id = room
                          messages = messages
                          next_after =
                            if rows.Length > limit then
                                Some((List.last messages).seq)
                            else
                                None }))

    member _.HasReadyWork =
        lock gate (fun () -> creating.IsSome || turns.Count > 0 || not (store.ActiveDeliveries()).IsEmpty)

    member this.TrySealIfDrained(hostBusy, seal) =
        lock gate (fun () -> not this.HasReadyWork && not (hostBusy ()) && seal ())

    member _.Stop() =
        let creation =
            lock gate (fun () ->
                shutdown.Cancel()

                creating
                |> Option.map (fun completion -> completion.Task :> Task)
                |> Option.defaultValue Task.CompletedTask)

        Task.WhenAll(creation, worker)

    interface IDisposable with
        member this.Dispose() =
            this.Stop().GetAwaiter().GetResult()
            shutdown.Dispose()
            signal.Dispose()
