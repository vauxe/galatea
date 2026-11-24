namespace Galatea.App.Backend

open System
open System.Collections.Generic
open System.Text
open System.Text.RegularExpressions
open System.Threading
open System.Threading.Tasks
open Galatea.Agent
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow
open Galatea.App.Tools
open Galatea.Protocol

type internal MemberStatus =
    { state: SessionRunState
      stepping: bool
      isolatedInput: string option
      question: QuestionSnapshot option }

type internal ChannelMemberDriver =
    { send: string -> string -> Result<string, IsolatedSendError>
      status: string -> MemberStatus option }

type internal CreatedChannelSession =
    { publish: unit -> unit
      rollback: unit -> unit }

type internal PreparedChannelMember =
    | ExistingMember of ChannelMember
    | NewSession of ChannelMember * create: (unit -> Result<CreatedChannelSession, string>)

    member this.memberInfo =
        match this with
        | ExistingMember member_
        | NewSession(member_, _) -> member_

[<RequireQualifiedAccess>]
type internal ChannelMemberEvent =
    | Input of receipt: string
    | Assistant of finalText: string option
    | Notice
    | Delta of text: string
    | TaskChanged
    | StateChanged

module internal ChannelRouting =
    let private mention =
        Regex(@"(?<![\p{L}\p{N}_@-])@([a-zA-Z0-9][a-zA-Z0-9_-]{0,63})(?![\p{L}\p{N}_-])")

    let mentions text =
        mention.Matches(text: string)
        |> Seq.map (fun item -> item.Groups[1].Value.ToLowerInvariant())
        |> Seq.distinct
        |> Seq.toList

    let sameHandle left right =
        String.Equals(left, right, StringComparison.OrdinalIgnoreCase)

    let canWake (member_: ChannelMember) =
        member_.actor_kind = ChannelActorKind.Session && not member_.muted

    let targets (channel: ChannelSnapshot) (message: ChannelMessage) =
        let mentions = Set.ofList message.mentions

        channel.members
        |> List.filter (fun member_ ->
            canWake member_
            && (message.sender_kind <> ChannelActorKind.Session
                || member_.actor_id <> message.sender_id)
            && (channel.kind = ChannelKind.Dm
                || mentions.Contains(member_.handle.ToLowerInvariant())
                || (message.sender_kind = ChannelActorKind.Human && mentions.Contains "all")))

    let memberOf kind actor handle =
        { actor_kind = kind
          actor_id = actor
          handle = handle
          muted = false
          last_seen_seq = 0L
          joined_at = 0L
          state = None
          question = None }

    let findHandle handle (channel: ChannelSnapshot) =
        channel.members
        |> List.tryFind (fun member_ -> sameHandle member_.handle handle)

    let findSession id (channel: ChannelSnapshot) =
        channel.members
        |> List.tryFind (fun member_ -> member_.actor_kind = ChannelActorKind.Session && member_.actor_id = id)

    let private quote (message: ChannelMessage) =
        let lines = message.content.ReplaceLineEndings("\n").Replace("\n", "\n> ")

        let sender =
            if message.sender_kind = ChannelActorKind.System then
                "System notice"
            else
                "@" + message.handle

        sender
        + " ("
        + message.sender_kind.key
        + ", "
        + string<int64> message.seq
        + "):\n> "
        + lines

    let maximumWakeMessages = 64

    let input (channel: ChannelSnapshot) (member_: ChannelMember) cause messages =
        let participants =
            channel.members
            |> List.map (fun participant -> "@" + participant.handle + " (" + participant.actor_kind.key + ")")
            |> String.concat ", "

        let header =
            [ yield "Channel " + HostJson.serialize channel.title + " (#" + channel.channel_id + ")"
              yield "You are @" + member_.handle + ". Members: " + participants
              yield
                  "Your final text goes to this channel. Keep private conversation, tool calls, and child work private."
              match cause with
              | Some seq -> yield "This wake follows channel message " + string<int64> seq + "."
              | None -> yield "The human requested a response from you." ]
            |> String.concat "\n\n"

        let omission = "\n\nEarlier unread channel messages exceeded the input limit."

        let mutable remaining =
            int ChannelLimits.maximumContentBytes * 4
            - Encoding.UTF8.GetByteCount(header + omission)

        let included =
            messages
            |> List.rev
            |> Seq.truncate maximumWakeMessages
            |> Seq.map quote
            |> Seq.takeWhile (fun text ->
                remaining <- remaining - Encoding.UTF8.GetByteCount text - 2
                remaining >= 0)
            |> Seq.toList
            |> List.rev

        [ yield header
          if messages.Length > included.Length then
              yield omission.TrimStart()
          yield! included ]
        |> String.concat "\n\n"

type private Relay =
    { mutable remaining: int
      announced: HashSet<string> }

type private Wake =
    { channel: string
      cause: int64 option
      relay: Relay }

type private ChannelTurn =
    { wake: Wake
      handle: string
      receipt: string
      mutable visible: bool
      mutable attached: bool
      mutable explicitPost: bool
      mutable finalText: string option }

module internal ChannelTool =
    [<Literal>]
    let name = "channel_send"

    let create (send: SessionId -> string -> string -> Result<ChannelMessage, string>) : ToolAdapter =
        { spec =
            { name = name
              description =
                "Publish to #<channel_id> or open a direct conversation with @handle. Queues replies asynchronously."
              schema =
                """{"type":"object","additionalProperties":false,"properties":{"target":{"type":"string"},"message":{"type":"string"}},"required":["target","message"]}""" }
          source = "Galatea"
          kind = ToolKind.Harness
          inlineWait = fun _ -> TimeSpan.FromSeconds 3.
          target = fun _ _ -> Ok Target.Nothing
          run =
            fun context arguments cancellation ->
                cancellation.ThrowIfCancellationRequested()

                result {
                    let! arguments = ToolJson.parseObject [ "target"; "message" ] arguments
                    let! target = ToolJson.requiredString arguments "target"
                    let! content = ToolJson.requiredString arguments "message"
                    do! ChannelLimits.content content
                    let! message = send context.session target content

                    return
                        Outcome.Returned
                            [ Part.Text("Posted to #" + message.channel_id + " (message " + message.id + ").") ]
                }
                |> Result.defaultWith Outcome.Failed
                |> Task.FromResult }

/// Owns in-process queues and reply scopes. Durable facts belong to ChannelStore.
type internal ChannelRouter
    (
        store: ChannelStore,
        gate: obj,
        driver: ChannelMemberDriver,
        publish: Notification -> unit,
        primaryHandle: string -> string option,
        candidates: string -> string list,
        failed: exn -> unit
    ) =
    let maxPending = 256
    let maximumMemberships = 64
    let pending = Dictionary<string, Queue<Wake>>()
    let turns = Dictionary<string, ChannelTurn>()
    let directRelays = Dictionary<string, Relay>()
    let mutable pendingCount = 0
    let signal = new SemaphoreSlim(0, 1)
    let shutdown = new CancellationTokenSource()

    let pulse () =
        if not shutdown.IsCancellationRequested && signal.CurrentCount = 0 then
            signal.Release() |> ignore

    let newRelay (channel: ChannelSnapshot) =
        { remaining = channel.ttl_budget
          announced = HashSet<string>() }

    let snapshot (channel: ChannelSnapshot) =
        let members =
            channel.members
            |> List.map (fun member_ ->
                if member_.actor_kind = ChannelActorKind.Session then
                    match driver.status member_.actor_id with
                    | Some current ->
                        let question =
                            match turns.TryGetValue member_.actor_id with
                            | true, turn when
                                turn.attached
                                && turn.visible
                                && turn.wake.channel = channel.channel_id
                                && current.isolatedInput = Some turn.receipt
                                ->
                                current.question
                            | _ -> None

                        { member_ with
                            state = Some current.state
                            question = question }
                    | None -> member_
                else
                    member_)

        { channel with members = members }

    let publishSnapshot (channel: ChannelSnapshot) =
        let current = snapshot channel
        publish (Notification.ChannelUpdated current)
        current

    let publishCurrent id =
        store.Get id |> Option.iter (publishSnapshot >> ignore)

    let emit (message: ChannelMessage) =
        publish (Notification.ChannelMessage(message.channel_id, message.session_id, message.handle, message))

    let notice channel text =
        store.Append(channel, ChannelActorKind.System, "system", "system", text, [])
        |> emit

    let live id =
        driver.status id
        |> Option.exists (fun state -> state.state <> SessionRunState.Closed)

    let enqueue session wake =
        let count =
            match pending.TryGetValue session with
            | true, queue -> queue.Count
            | _ -> 0

        if pendingCount >= maxPending || count >= 32 then
            false
        else
            let queue =
                match pending.TryGetValue session with
                | true, queue -> queue
                | _ ->
                    let queue = Queue<Wake>()
                    pending.Add(session, queue)
                    queue

            queue.Enqueue wake
            pendingCount <- pendingCount + 1
            pulse ()
            true

    let route (channel: ChannelSnapshot) relay (message: ChannelMessage) =
        let automatic = message.sender_kind = ChannelActorKind.Session
        let mutable full = false

        for member_ in
            ChannelRouting.targets channel message
            |> List.filter (fun member_ -> live member_.actor_id) do
            if not automatic || relay.remaining > 0 then
                let wake =
                    { channel = channel.channel_id
                      cause = Some message.seq
                      relay = relay }

                if enqueue member_.actor_id wake then
                    if automatic then
                        relay.remaining <- relay.remaining - 1
                else
                    full <- true

            elif relay.announced.Add channel.channel_id then
                notice
                    channel.channel_id
                    "The relay reached its TTL limit. A new human message or trigger starts a new relay."

        if full then
            notice channel.channel_id "A member's wake queue is full. Use trigger to request a reply later."

    let append (channel: ChannelSnapshot) (sender: ChannelMember) relay text =
        let message =
            store.Append(
                channel.channel_id,
                sender.actor_kind,
                sender.actor_id,
                sender.handle,
                text,
                ChannelRouting.mentions text
            )

        if
            sender.actor_kind = ChannelActorKind.Session
            && sender.last_seen_seq = channel.latest_seq
        then
            store.Seen(channel.channel_id, sender.actor_id, message.seq)

        emit message
        route channel relay message
        publishCurrent channel.channel_id
        message

    let enabled (channel: ChannelSnapshot) =
        result {
            do! check (not channel.archived) "The channel is archived."
            do! check (channel.kind <> ChannelKind.Dm || channel.members.Length = 2) "A DM needs two members."
        }

    let finish session (turn: ChannelTurn) =
        turns.Remove session |> ignore

        if turn.attached && turn.visible && not turn.explicitPost then
            let finalText =
                turn.finalText
                |> Option.map (UnicodeText.prefixUtf8Bytes ChannelLimits.maximumContentBytes)

            match finalText, store.Get turn.wake.channel with
            | Some text, Some channel when not (String.IsNullOrWhiteSpace text) && Result.isOk (enabled channel) ->
                ChannelRouting.findSession session channel
                |> Option.filter (fun _ -> live session)
                |> Option.iter (fun sender -> append channel sender turn.wake.relay text |> ignore)
            | _ -> ()

    let activeTurn session =
        match turns.TryGetValue session with
        | true, turn ->
            if
                driver.status session
                |> Option.exists (fun current -> current.isolatedInput = Some turn.receipt)
            then
                Some turn
            else
                finish session turn
                None
        | _ -> None

    let dispatch session (wake: Wake) =
        match store.Get wake.channel with
        | Some channel when Result.isOk (enabled channel) ->
            match ChannelRouting.findSession session channel with
            | Some member_ when
                ChannelRouting.canWake member_
                && (wake.cause |> Option.forall (fun seq -> seq > member_.last_seen_seq))
                ->
                let messages =
                    store.Recent(wake.channel, member_.last_seen_seq, ChannelRouting.maximumWakeMessages + 1)

                let input = ChannelRouting.input channel member_ wake.cause messages

                match driver.send session input with
                | Ok receipt ->
                    directRelays.Remove session |> ignore

                    turns.Add(
                        session,
                        { wake = wake
                          handle = member_.handle
                          receipt = receipt
                          visible = true
                          attached = false
                          explicitPost = false
                          finalText = None }
                    )

                    store.Seen(wake.channel, session, channel.latest_seq)
                    publishCurrent wake.channel
                    true
                | Error IsolatedSendError.Busy -> false
                | Error(IsolatedSendError.Unavailable _) ->
                    notice
                        wake.channel
                        ("@" + member_.handle + " could not start a channel turn. Use trigger to retry.")

                    publishCurrent wake.channel
                    true
            | _ -> true
        | _ -> true

    let pump () =
        for session in pending.Keys |> Seq.toArray do
            let queue = pending[session]

            if not (turns.ContainsKey session) then
                match driver.status session with
                | Some { state = SessionRunState.Idle } ->
                    let mutable ready = true

                    while ready && queue.Count > 0 && not (turns.ContainsKey session) do
                        ready <- dispatch session (queue.Peek())

                        if ready then
                            queue.Dequeue() |> ignore
                            pendingCount <- pendingCount - 1
                | Some { state = SessionRunState.Running | SessionRunState.Waiting } -> ()
                | _ ->
                    pendingCount <- pendingCount - queue.Count
                    queue.Clear()

            if queue.Count = 0 then
                pending.Remove session |> ignore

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
            // boundary: A routing worker fault stops the owning host so queued work cannot disappear silently.
            | failure -> failed failure
        }

    let clearPending predicate =
        for session in pending.Keys |> Seq.toArray do
            let queue = pending[session]
            let remaining = queue |> Seq.filter (predicate session >> not) |> Seq.toArray
            pendingCount <- pendingCount - queue.Count + remaining.Length

            if remaining.Length = 0 then
                pending.Remove session |> ignore
            else
                pending[session] <- Queue<Wake>(remaining)

    let revoke predicate =
        clearPending predicate

        for KeyValue(session, turn) in turns do
            if predicate session turn.wake then
                turn.visible <- false

    let get channel =
        store.Get channel |> ofOption "Channel is unavailable."

    let newMembers (existing: ChannelMember list) prepared =
        let additions =
            prepared |> List.map (fun (entry: PreparedChannelMember) -> entry.memberInfo)

        let members = existing @ additions

        let handles =
            members
            |> List.map (fun member_ -> member_.handle.ToLowerInvariant())
            |> Set.ofList

        let actors =
            members
            |> List.map (fun member_ -> member_.actor_kind, member_.actor_id)
            |> Set.ofList

        let rec createSessions created =
            function
            | [] ->
                created |> List.rev |> List.iter (fun entry -> entry.publish ())
                Ok additions
            | ExistingMember _ :: rest -> createSessions created rest
            | NewSession(_, create) :: rest ->
                let undo () =
                    created |> List.iter (fun entry -> entry.rollback ())

                let attempt =
                    try
                        create ()
                    with _ ->
                        undo ()
                        reraise ()

                match attempt with
                | Ok entry -> createSessions (entry :: created) rest
                | Error detail ->
                    undo ()
                    Error detail

        result {
            do! check (handles.Count = members.Length) "A channel cannot have duplicate handles."
            do! check (actors.Count = members.Length) "A channel cannot have duplicate members."

            for entry in prepared do
                let member_ = entry.memberInfo

                match entry with
                | ExistingMember _ when member_.actor_kind = ChannelActorKind.Session ->
                    do!
                        check
                            (primaryHandle member_.actor_id |> Option.isSome)
                            "Only open root Sessions can join a channel."
                | _ -> ()

                if member_.actor_kind = ChannelActorKind.Session then
                    do!
                        check
                            ((store.SessionChannels member_.actor_id).Length < maximumMemberships)
                            ("The Session is already in " + string<int> maximumMemberships + " channels.")

            return! createSessions [] prepared
        }

    let clearSession session deleteBinding =
        turns.Remove session |> ignore
        directRelays.Remove session |> ignore
        clearPending (fun id _ -> id = session)

        for channel in store.RemoveSession(session, deleteBinding) do
            match store.Get channel with
            | Some row ->
                if row.kind = ChannelKind.Dm then
                    revoke (fun _ wake -> wake.channel = channel)

                publishSnapshot row |> ignore
            | None -> ()

    let listChannels (after, limit) =
        result {
            let found = store.List(after, limit + 1)
            let items = found |> List.truncate limit |> List.map snapshot

            let next =
                if found.Length > limit then
                    Some((List.last items).channel_id)
                else
                    None

            return ChannelReply.Listed(items, next)
        }

    let findChannel channel =
        result {
            let! row = get channel
            return ChannelReply.Found(snapshot row)
        }

    let subscribe channel =
        result {
            let! row = traverseOption get channel
            return ChannelReply.Subscribed(Option.map snapshot row)
        }

    let update (channel, title, ttl, archived) =
        result {
            let! _ = get channel
            let! title = traverseOption ChannelLimits.title title
            let! ttl = traverseOption ChannelLimits.ttl ttl

            let row =
                store.Update(channel, title, ttl, archived)
                |> Option.defaultWith (fun () -> invalidOp "Expected the channel being updated to exist.")

            if row.archived then
                revoke (fun _ wake -> wake.channel = channel)

            return ChannelReply.Updated(publishSnapshot row)
        }

    let deleteChannel channel =
        result {
            let! _ = get channel
            store.Delete channel
            revoke (fun _ wake -> wake.channel = channel)
            publish (Notification.ChannelDeleted channel)
            return ChannelReply.Deleted channel
        }

    let removeMember (channel, handle) =
        result {
            let! row = get channel
            let! member_ = ChannelRouting.findHandle handle row |> ofOption "No member has that handle."
            let remaining = store.Remove(channel, handle)

            if remaining.kind = ChannelKind.Dm then
                revoke (fun _ wake -> wake.channel = channel)
            elif member_.actor_kind = ChannelActorKind.Session then
                revoke (fun session wake -> session = member_.actor_id && wake.channel = channel)

            return ChannelReply.MemberRemoved(publishSnapshot remaining)
        }

    let setMuted (channel, handle, muted) =
        result {
            let! row = get channel
            let! member_ = ChannelRouting.findHandle handle row |> ofOption "No member has that handle."

            if muted && member_.actor_kind = ChannelActorKind.Session then
                clearPending (fun session wake -> session = member_.actor_id && wake.channel = channel)

            return ChannelReply.Muted(store.SetMuted(channel, handle, muted) |> publishSnapshot)
        }

    let postChannel (channel, handle, content) =
        result {
            let! row = get channel
            do! enabled row
            do! ChannelLimits.content content

            let humans =
                row.members
                |> List.filter (fun member_ -> member_.actor_kind = ChannelActorKind.Human)

            let! sender =
                match handle, humans with
                | None, [ human ] -> Ok human
                | None, _ -> Error "Choose a human member's handle for this post."
                | Some handle, _ ->
                    humans
                    |> List.tryFind (fun human -> ChannelRouting.sameHandle human.handle handle)
                    |> ofOption "The sender must be a human channel member."

            return ChannelReply.Posted(append row sender (newRelay row) content)
        }

    let trigger (channel, handle) =
        result {
            let! row = get channel
            do! enabled row
            let! member_ = ChannelRouting.findHandle handle row |> ofOption "No member has that handle."
            do! check (ChannelRouting.canWake member_ && live member_.actor_id) "The member cannot be woken."

            let wake =
                { channel = channel
                  cause = None
                  relay = newRelay row }

            do! check (enqueue member_.actor_id wake) "The member's wake queue is full."
            return ChannelReply.Triggered(channel, member_.handle)
        }

    let history (channel, after, limit) =
        result {
            let! _ = get channel
            let found = store.History(channel, after, limit + 1)
            let messages = List.truncate limit found

            let next =
                if found.Length > limit then
                    Some((List.last messages).seq)
                else
                    None

            return
                ChannelReply.History
                    { channel_id = channel
                      messages = messages
                      next_after = next }
        }

    let requestWhileRunning run =
        lock gate (fun () ->
            if shutdown.IsCancellationRequested then
                Error "Channel routing is stopping."
            else
                run ())

    let createChannel kind title ttl members prepareMember =
        result {
            let members =
                if kind = ChannelKind.Group && List.isEmpty members then
                    [ ChannelMemberSpec.Human "user" ]
                else
                    members

            do! ChannelLimits.title title |> Result.map ignore
            let! ttl = ChannelLimits.ttl ttl

            do!
                check
                    (members.Length <= ChannelLimits.maximumMembers
                     && (kind <> ChannelKind.Dm || members.Length = 2))
                    "A group allows up to 16 members and a DM requires two."

            let! prepared = traverse prepareMember members

            return!
                requestWhileRunning (fun () ->
                    newMembers [] prepared
                    |> Result.map (fun additions ->
                        ChannelReply.Created(store.Create(kind, title, ttl, additions) |> publishSnapshot)))
        }

    let addMember channel spec prepareMember =
        result {
            let! entry = prepareMember spec

            return!
                requestWhileRunning (fun () ->
                    result {
                        let! row = get channel

                        let capacity =
                            if row.kind = ChannelKind.Dm then
                                2
                            else
                                ChannelLimits.maximumMembers

                        do! check (row.members.Length < capacity) "The channel is full."
                        let! additions = newMembers row.members [ entry ]
                        return ChannelReply.MemberAdded(store.Add(row, List.exactlyOne additions) |> publishSnapshot)
                    })
        }

    member _.Reconcile() =
        lock gate (fun () ->
            for actor in store.MemberSessions() do
                match driver.status actor with
                | None -> clearSession actor true
                | Some { state = SessionRunState.Closed } -> clearSession actor false
                | _ -> ())

    member _.RemoveSession(session, deleteBinding) =
        lock gate (fun () -> clearSession session deleteBinding)

    member _.OnEvent(session, event) =
        lock gate (fun () ->
            if not shutdown.IsCancellationRequested then
                match event, activeTurn session with
                | ChannelMemberEvent.Input receipt, Some turn when receipt = turn.receipt -> turn.attached <- true
                | ChannelMemberEvent.Input _, Some turn -> finish session turn
                | ChannelMemberEvent.Assistant text, Some turn when turn.attached -> turn.finalText <- text
                | ChannelMemberEvent.Notice, Some turn -> turn.finalText <- None
                | ChannelMemberEvent.Delta text, Some turn when turn.attached && turn.visible && not turn.explicitPost ->
                    let text = UnicodeText.prefixUtf8Bytes ChannelLimits.maximumContentBytes text
                    publish (Notification.ChannelDelta(turn.wake.channel, session, turn.handle, text))
                | _ -> ()

                match event with
                | ChannelMemberEvent.StateChanged ->
                    if
                        driver.status session
                        |> Option.forall (fun state -> not state.stepping && state.state <> SessionRunState.Waiting)
                    then
                        directRelays.Remove session |> ignore

                    store.SessionChannels session |> List.iter publishCurrent
                    pulse ()
                | ChannelMemberEvent.Input _ ->
                    directRelays.Remove session |> ignore
                    store.SessionChannels session |> List.iter publishCurrent
                | ChannelMemberEvent.TaskChanged ->
                    store.SessionChannels session |> List.iter publishCurrent
                    pulse ()
                | _ -> ())

    member _.Send(session, target: string, text) =
        lock gate (fun () ->
            result {
                do! check (not shutdown.IsCancellationRequested) "Channel routing is stopping."
                let turn = activeTurn session |> Option.filter _.attached

                let! ownHandle =
                    primaryHandle session
                    |> ofOption "channel_send is available to open root Sessions."

                let! channel =
                    if target.StartsWith("#", StringComparison.Ordinal) then
                        RequestChecks.identity "$.target" (target.Substring 1) |> Result.bind get
                    elif target.StartsWith("@", StringComparison.Ordinal) then
                        result {
                            let! handle = CollaborationChecks.handle "$.target" (target.Substring 1)

                            let matches =
                                store.FindHandle(handle, session) @ candidates handle
                                |> List.distinct
                                |> List.filter (fun other -> other <> session && (primaryHandle other).IsSome)

                            let! other =
                                match matches with
                                | [ other ] -> Ok other
                                | [] -> Error "No other open root Session has that handle."
                                | _ -> Error "That handle is ambiguous. Specify a channel ID."

                            let! otherHandle =
                                if ChannelRouting.sameHandle ownHandle handle then
                                    CollaborationChecks.handle "$.target" other
                                else
                                    Ok handle

                            let left = ChannelRouting.memberOf ChannelActorKind.Session session ownHandle
                            let right = ChannelRouting.memberOf ChannelActorKind.Session other otherHandle

                            let! channel, created = store.EnsureDm(left, right, maximumMemberships)

                            if created then
                                publishSnapshot channel |> ignore

                            return channel
                        }
                    else
                        Error "The target must begin with @ or #."

                do! enabled channel

                let! sender =
                    ChannelRouting.findSession session channel
                    |> ofOption "The Session is not a channel member."

                let relay =
                    match turn with
                    | Some turn -> turn.wake.relay
                    | None ->
                        match directRelays.TryGetValue session with
                        | true, relay -> relay
                        | _ ->
                            let relay = newRelay channel
                            directRelays.Add(session, relay)
                            relay

                let message = append channel sender relay text

                turn
                |> Option.filter (fun turn -> turn.wake.channel = channel.channel_id)
                |> Option.iter (fun turn -> turn.explicitPost <- true)

                return message
            })

    member _.Request(request, prepareMember) =
        match request with
        | ChannelRequest.Create(kind, title, ttl, members) -> createChannel kind title ttl members prepareMember
        | ChannelRequest.AddMember(channel, spec) -> addMember channel spec prepareMember
        | ChannelRequest.List(after, limit) -> requestWhileRunning (fun () -> listChannels (after, limit))
        | ChannelRequest.Get channel -> requestWhileRunning (fun () -> findChannel channel)
        | ChannelRequest.Subscribe channel -> requestWhileRunning (fun () -> subscribe channel)
        | ChannelRequest.Update(channel, title, ttl, archived) ->
            requestWhileRunning (fun () -> update (channel, title, ttl, archived))
        | ChannelRequest.Delete channel -> requestWhileRunning (fun () -> deleteChannel channel)
        | ChannelRequest.RemoveMember(channel, handle) -> requestWhileRunning (fun () -> removeMember (channel, handle))
        | ChannelRequest.SetMuted(channel, handle, muted) ->
            requestWhileRunning (fun () -> setMuted (channel, handle, muted))
        | ChannelRequest.Post(channel, handle, content) ->
            requestWhileRunning (fun () -> postChannel (channel, handle, content))
        | ChannelRequest.Trigger(channel, handle) -> requestWhileRunning (fun () -> trigger (channel, handle))
        | ChannelRequest.History(channel, after, limit) ->
            requestWhileRunning (fun () -> history (channel, after, limit))

    member _.HasReadyWork =
        lock gate (fun () ->
            (pending.Keys
             |> Seq.exists (fun session ->
                 driver.status session
                 |> Option.exists (fun state -> state.state = SessionRunState.Idle)))
            || (turns.Keys
                |> Seq.exists (fun session ->
                    driver.status session
                    |> Option.exists (fun state -> state.state <> SessionRunState.Waiting))))

    member _.Stop() = lock gate shutdown.Cancel

    interface IDisposable with
        member this.Dispose() =
            this.Stop()
            worker.GetAwaiter().GetResult()
            shutdown.Dispose()
            signal.Dispose()
