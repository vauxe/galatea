namespace Galatea.App.Backend

open System
open System.Collections.Generic
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.Json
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
      status: string -> MemberStatus option
      isolatedInput: string -> string option }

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
    | Assistant of message: string * finalText: string option
    | Notice
    | Delta of text: string
    | TaskChanged
    | StateChanged

type private Relay =
    { mutable remaining: int
      announced: HashSet<string> }

type private Wake =
    { channel: string
      mutable cause: int64 option
      relay: Relay }

type private ChannelTurn =
    { wake: Wake
      handle: string
      receipt: string
      seenThrough: int64
      mutable state: ChannelTurnState }

module internal ChannelTool =
    [<Literal>]
    let name = "channel_send"

    let create (send: SessionId -> string -> string -> Result<ChannelMessage, string>) : ToolAdapter =
        { spec =
            { name = name
              description =
                "Publish to #<channel_id> or open a direct conversation with @handle. Pass wait: true to park the current turn after posting."
              schema =
                """{"type":"object","additionalProperties":false,"properties":{"target":{"type":"string"},"message":{"type":"string"},"wait":{"type":"boolean"}},"required":["target","message"]}""" }
          source = ToolSource.Local "Galatea"
          kind = ToolKind.Harness
          inlineWait = fun _ -> TimeSpan.FromSeconds 3.
          target = fun _ _ -> Ok Target.Nothing
          run =
            fun context arguments cancellation ->
                cancellation.ThrowIfCancellationRequested()

                result {
                    let! arguments = ToolJson.parseObject [ "target"; "message"; "wait" ] arguments
                    let! target = ToolJson.requiredString arguments "target"
                    let! content = ToolJson.requiredString arguments "message"
                    let! wait = ToolJson.optionalBool arguments "wait"
                    do! ChannelLimits.content content
                    let! message = send context.session target content

                    let posted = "Posted to #" + message.channel_id + " (message " + message.id + ")."

                    if wait = Some true then
                        context.yieldTurn ()
                        return Outcome.Returned [ Part.Text(posted + " Waiting for replies.") ]
                    else
                        return Outcome.Returned [ Part.Text posted ]
                }
                |> Result.defaultWith Outcome.Failed
                |> Task.FromResult }

module internal ChannelReadTool =
    let private maximumMessages = 64

    let private nonnegative (value: JsonElement) =
        match value.ValueKind with
        | JsonValueKind.Number ->
            match value.TryGetInt64() with
            | true, number when number >= 0L -> Some number
            | _ -> None
        | _ -> None

    let private optional name parse (arguments: JsonElement) =
        match arguments.TryGetProperty(name: string) with
        | true, value when value.ValueKind <> JsonValueKind.Null -> parse value |> Result.map Some
        | _ -> Ok None

    let private sequences (value: JsonElement) =
        if
            value.ValueKind = JsonValueKind.Array
            && value.GetArrayLength() <= maximumMessages
        then
            value.EnumerateArray()
            |> Seq.toList
            |> traverse (fun item ->
                nonnegative item
                |> Option.filter (fun seq -> seq > 0L)
                |> ofOption "'seqs' must contain positive 64-bit integers.")
        else
            Error "'seqs' must be an array of up to 64 sequence numbers."

    let private format explicit limit (messages: ChannelMessage list) =
        let mutable remaining = int ChannelRouting.maximumReadBytes - 128

        let included =
            messages
            |> Seq.truncate limit
            |> Seq.map (fun message -> message.seq, ChannelRouting.quote message)
            |> Seq.takeWhile (fun (_, text) ->
                remaining <- remaining - Encoding.UTF8.GetByteCount text - 2
                remaining >= 0)
            |> Seq.toList

        [ if included.IsEmpty then
              yield "No channel messages found."
          yield! List.map snd included
          if included.Length < messages.Length then
              if explicit then
                  yield string<int> (messages.Length - included.Length) + " matching messages omitted."
              else
                  yield "next_after: " + string<int64> (List.last included |> fst) ]
        |> String.concat "\n\n"

    let rec private inlineParts text =
        // The host retains oversized text in a file. Keep the whole page and its cursor visible to the model.
        let head = UnicodeText.prefixUtf8Bytes ChannelLimits.maximumContentBytes text

        [ yield Part.Text head
          if head.Length < text.Length then
              yield! inlineParts (text.Substring head.Length) ]

    let create
        (read: SessionId -> string -> int64 option -> int64 list option -> int -> Result<ChannelMessage list, string>)
        : ToolAdapter =
        { spec =
            { name = "channel_read"
              description = "Read channel history after a cursor or by specific sequence numbers."
              schema =
                """{"type":"object","additionalProperties":false,"properties":{"target":{"type":"string"},"after":{"type":"integer","minimum":0},"seqs":{"type":"array","maxItems":64,"items":{"type":"integer","minimum":1}},"limit":{"type":"integer","minimum":1,"maximum":64}},"required":["target"]}""" }
          source = ToolSource.Local "Galatea"
          kind = ToolKind.Harness
          inlineWait = fun _ -> TimeSpan.FromSeconds 3.
          target = fun _ _ -> Ok Target.Nothing
          run =
            fun context arguments cancellation ->
                cancellation.ThrowIfCancellationRequested()

                result {
                    let! arguments = ToolJson.parseObject [ "target"; "after"; "seqs"; "limit" ] arguments
                    let! target = ToolJson.requiredString arguments "target"

                    let! after =
                        optional
                            "after"
                            (nonnegative >> ofOption "'after' must be a non-negative 64-bit integer.")
                            arguments

                    let! seqs = optional "seqs" sequences arguments
                    let! limit = ToolJson.optionalInt arguments "limit" 1 maximumMessages
                    do! check (after.IsNone || seqs.IsNone) "Provide either 'after' or 'seqs'."
                    let limit = defaultArg limit 32
                    let fetch = if seqs.IsSome then maximumMessages else limit + 1
                    let! messages = read context.session target after seqs fetch
                    return Outcome.Returned(inlineParts (format seqs.IsSome limit messages))
                }
                |> Result.defaultWith Outcome.Failed
                |> Task.FromResult }

/// Owns in-process queues and reply scopes. Durable facts belong to ChannelStore.
[<RequireQualifiedAccess>]
type private MemberChanges =
    | Idle
    | Active of count: int * completion: TaskCompletionSource<unit>

type internal ChannelRouter
    (
        store: ChannelStore,
        driver: ChannelMemberDriver,
        publish: Notification -> unit,
        primaryHandle: string -> string option,
        candidates: string -> string list,
        failed: exn -> unit
    ) =
    // Service -> Router -> Host scheduling -> Store. Router callbacks read immutable presentation snapshots.
    // Member creation and its publication run outside this gate, so they cannot acquire Service in reverse.
    let gate = obj ()
    let maximumMemberships = 64
    let pending = Dictionary<string, Queue<Wake>>()
    let turns = Dictionary<string, ChannelTurn>()

    let hasReadyWork () =
        (pending.Keys
         |> Seq.exists (fun session ->
             driver.status session
             |> Option.exists (fun state -> state.state = SessionRunState.Idle)))
        || (turns.Keys
            |> Seq.exists (fun session ->
                driver.status session
                |> Option.exists (fun state -> state.state <> SessionRunState.Waiting)))

    let directRelays = Dictionary<string, Relay>()
    let provisionalSessions = HashSet<string>()

    let primaryHandle session =
        if provisionalSessions.Contains session then
            None
        else
            primaryHandle session

    let mutable pendingCount = 0
    let signal = new SemaphoreSlim(0, 1)
    let shutdown = new CancellationTokenSource()
    let mutable memberChanges = MemberChanges.Idle

    let changeMembers run =
        let admitted =
            lock gate (fun () ->
                if shutdown.IsCancellationRequested then
                    false
                else
                    memberChanges <-
                        match memberChanges with
                        | MemberChanges.Idle ->
                            MemberChanges.Active(
                                1,
                                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
                            )
                        | MemberChanges.Active(count, completion) -> MemberChanges.Active(count + 1, completion)

                    true)

        if not admitted then
            Error "Channel routing is stopping."
        else
            try
                run ()
            finally
                lock gate (fun () ->
                    match memberChanges with
                    | MemberChanges.Active(1, completion) ->
                        memberChanges <- MemberChanges.Idle
                        completion.SetResult()
                    | MemberChanges.Active(count, completion) ->
                        memberChanges <- MemberChanges.Active(count - 1, completion)
                    | MemberChanges.Idle -> invalidOp "No channel member request is active.")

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
                                ChannelTurnState.attached turn.state
                                && ChannelTurnState.visible turn.state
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

    let systemMessage channel text =
        let message =
            store.Append(channel, ChannelActorKind.System, "system", "system", text, [])

        emit message
        message

    let notice channel text = systemMessage channel text |> ignore

    let live id =
        not (provisionalSessions.Contains id)
        && (driver.status id
            |> Option.exists (fun state -> state.state <> SessionRunState.Closed))

    let enqueue session wake charge =
        let queue =
            match pending.TryGetValue session with
            | true, queue -> queue
            | _ -> Queue<Wake>()

        let existing =
            queue
            |> Seq.tryFind (fun entry -> entry.channel = wake.channel && obj.ReferenceEquals(entry.relay, wake.relay))

        match ChannelRouting.admitWake existing.IsSome charge wake.relay.remaining pendingCount queue.Count with
        | WakeAdmission.Coalesced ->
            let entry = Option.get existing
            entry.cause <- ChannelRouting.coalesceCause entry.cause wake.cause
            WakeAdmission.Coalesced
        | WakeAdmission.Exhausted -> WakeAdmission.Exhausted
        | WakeAdmission.Full -> WakeAdmission.Full
        | WakeAdmission.Queued ->
            if queue.Count = 0 then
                pending[session] <- queue

            queue.Enqueue wake
            pendingCount <- pendingCount + 1

            if charge then
                wake.relay.remaining <- wake.relay.remaining - 1

            pulse ()
            WakeAdmission.Queued

    let route (channel: ChannelSnapshot) relay (message: ChannelMessage) targets =
        let automatic = message.sender_kind <> ChannelActorKind.Human
        let mutable full = false

        for member_ in targets do
            let wake =
                { channel = channel.channel_id
                  cause = Some message.seq
                  relay = relay }

            match enqueue member_.actor_id wake automatic with
            | WakeAdmission.Full -> full <- true
            | WakeAdmission.Exhausted when relay.announced.Add channel.channel_id ->
                notice
                    channel.channel_id
                    "The relay reached its TTL limit. A new human message or trigger starts a new relay."
            | _ -> ()

        if full then
            notice channel.channel_id "A member's wake queue is full. Use trigger to request a reply later."

    let publishMessage (channel: ChannelSnapshot) (sender: ChannelMember) relay (message: ChannelMessage) =
        if
            sender.actor_kind = ChannelActorKind.Session
            && sender.last_seen_seq = channel.latest_seq
        then
            store.Seen(channel.channel_id, sender.actor_id, message.seq)

        emit message

        let routing =
            { channel with
                members = channel.members |> List.filter (fun m -> live m.actor_id) }

        route channel relay message (ChannelRouting.targets routing message)
        publishCurrent channel.channel_id

    let append (channel: ChannelSnapshot) (sender: ChannelMember) relay text mentions =
        let message =
            store.Append(channel.channel_id, sender.actor_kind, sender.actor_id, sender.handle, text, mentions)

        publishMessage channel sender relay message
        message

    let enabled (channel: ChannelSnapshot) =
        result {
            do! check (not channel.archived) "The channel is archived."
            do! check (channel.kind <> ChannelKind.Dm || channel.members.Length = 2) "A DM needs two members."
        }

    let finish session (turn: ChannelTurn) =
        turns.Remove session |> ignore

        if ChannelTurnState.needsReply turn.state then
            match store.Get turn.wake.channel with
            | Some channel when Result.isOk (enabled channel) ->
                let reply =
                    if ChannelTurnState.attached turn.state then
                        ChannelTurnState.reply turn.state
                        |> Option.filter (snd >> String.IsNullOrWhiteSpace >> not)
                    else
                        None

                let published =
                    match reply, ChannelRouting.findSession session channel with
                    | Some(message, text), Some sender when live session ->
                        let prefix, suffix =
                            if Encoding.UTF8.GetByteCount text > int ChannelLimits.maximumContentBytes then
                                let suffix =
                                    "\n\n[Truncated at 16 KiB; full reply in Session "
                                    + session
                                    + ", message "
                                    + message
                                    + ".]"

                                let remaining =
                                    ChannelLimits.maximumContentBytes - int64 (Encoding.UTF8.GetByteCount suffix)

                                UnicodeText.prefixUtf8Bytes remaining text, suffix
                            else
                                text, ""

                        let mentions = ChannelRouting.mentionsThrough prefix.Length text
                        append channel sender turn.wake.relay (prefix + suffix) mentions |> ignore
                        true
                    | _ -> false

                if not published then
                    let message =
                        systemMessage channel.channel_id ("@" + turn.handle + " ended its turn without a reply.")

                    let targets =
                        channel.coordinator
                        |> Option.filter (ChannelRouting.sameHandle turn.handle >> not)
                        |> Option.bind (fun coord -> ChannelRouting.findHandle coord channel)
                        |> Option.filter (fun coord -> ChannelRouting.canWake coord && live coord.actor_id)
                        |> Option.toList

                    route channel turn.wake.relay message targets
                    publishCurrent channel.channel_id
            | _ -> ()

    let activeTurn settle session =
        match turns.TryGetValue session with
        | true, turn when driver.isolatedInput session = Some turn.receipt -> Some turn
        | true, turn ->
            if settle then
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

                let input = ChannelRouting.input (snapshot channel) member_ wake.cause messages

                match driver.send session input with
                | Ok receipt ->
                    directRelays.Remove session |> ignore

                    turns.Add(
                        session,
                        { wake = wake
                          handle = member_.handle
                          receipt = receipt
                          seenThrough = channel.latest_seq
                          state =
                            ChannelTurnState.Pending(
                                if ChannelRouting.isCoordinator member_.handle channel then
                                    ReplyAudience.Coordinator
                                else
                                    ReplyAudience.Channel
                            ) }
                    )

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
                | Some { state = SessionRunState.Idle
                         stepping = false } ->
                    let mutable ready = true

                    while ready && queue.Count > 0 && not (turns.ContainsKey session) do
                        ready <- dispatch session (queue.Peek())

                        if ready then
                            queue.Dequeue() |> ignore
                            pendingCount <- pendingCount - 1
                | Some { state = SessionRunState.Idle | SessionRunState.Running | SessionRunState.Waiting } -> ()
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
                turn.state <- ChannelTurnState.revoke turn.state

    let get channel =
        store.Get channel |> ofOption "Channel is unavailable."

    let newMembers existing prepared commit =
        let additions =
            prepared |> List.map (fun (entry: PreparedChannelMember) -> entry.memberInfo)

        let validate () =
            result {
                do! check (not shutdown.IsCancellationRequested) "Channel routing is stopping."
                let! existing = existing ()
                do! ChannelRouting.validateMembers (existing @ additions)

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
            }

        let provisional =
            prepared
            |> List.choose (function
                | NewSession(member_, _) -> Some member_.actor_id
                | ExistingMember _ -> None)

        let releaseProvisional () =
            for session in provisional do
                provisionalSessions.Remove session |> ignore

        let rec createSessions created =
            function
            | [] ->
                let committed =
                    try
                        lock gate (fun () ->
                            result {
                                do! validate ()
                                let! committed = commit additions
                                releaseProvisional ()
                                return committed
                            })
                    with _ ->
                        created |> List.iter (fun entry -> entry.rollback ())
                        reraise ()

                match committed with
                | Ok committed ->
                    created |> List.rev |> List.iter (fun entry -> entry.publish ())
                    Ok committed
                | Error detail ->
                    created |> List.iter (fun entry -> entry.rollback ())
                    Error detail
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
            do!
                lock gate (fun () ->
                    result {
                        do! validate ()

                        for session in provisional do
                            provisionalSessions.Add session |> ignore
                    })

            try
                return! createSessions [] prepared
            finally
                lock gate releaseProvisional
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

    let update (channel, title, ttl, archived, coordinator: string option option) =
        result {
            let! current = get channel
            let! title = traverseOption ChannelLimits.title title
            let! ttl = traverseOption ChannelLimits.ttl ttl

            do!
                check
                    (current.kind = ChannelKind.Group || coordinator.IsNone)
                    "Only group channels can have a coordinator."

            let! coordinator =
                coordinator
                |> traverseOption (
                    traverseOption (fun handle ->
                        result {
                            let! handle = CollaborationChecks.handle "$.coordinator" handle
                            let! member_ = ChannelRouting.coordinatorMember current.members handle

                            do!
                                check
                                    (live member_.actor_id)
                                    "The coordinator must be an unmuted, open Session member."

                            return member_.handle
                        })
                )

            let row =
                store.Update(channel, title, ttl, archived, coordinator)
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

            do!
                check
                    (not (ChannelRouting.isCoordinator member_.handle row))
                    "Reassign or clear the channel coordinator first."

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

            do!
                check
                    (not muted || not (ChannelRouting.isCoordinator member_.handle row))
                    "Reassign or clear the channel coordinator first."

            if muted && member_.actor_kind = ChannelActorKind.Session then
                clearPending (fun session wake -> session = member_.actor_id && wake.channel = channel)

            return ChannelReply.Muted(store.SetMuted(channel, handle, muted) |> publishSnapshot)
        }

    let postDigest (handle: string option) (content: string) =
        use bytes = new MemoryStream()
        use writer = new BinaryWriter(bytes, Encoding.UTF8)
        writer.Write("channel_post")
        writer.Write(handle.IsSome)
        handle |> Option.iter (fun handle -> writer.Write(handle.ToUpperInvariant()))
        writer.Write(content)
        Convert.ToHexStringLower(SHA256.HashData(bytes.GetBuffer().AsSpan(0, int bytes.Length)))

    let postChannel requestId (channel, handle, content) =
        let sender (row: ChannelSnapshot) =
            result {
                do! enabled row
                do! ChannelLimits.content content

                let humans =
                    row.members
                    |> List.filter (fun member_ -> member_.actor_kind = ChannelActorKind.Human)

                match handle, humans with
                | None, [ human ] -> return human
                | None, _ -> return! Error "Choose a human member's handle for this post."
                | Some handle, _ ->
                    return!
                        humans
                        |> List.tryFind (fun human -> ChannelRouting.sameHandle human.handle handle)
                        |> ofOption "The sender must be a human channel member."
            }

        result {
            let client =
                { id = requestId
                  digest = postDigest handle content }

            let! message, admitted = store.Post(channel, client, content, ChannelRouting.mentions content, sender)

            admitted
            |> Option.iter (fun (row, sender) -> publishMessage row sender (newRelay row) message)

            return ChannelReply.Posted message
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

            do! check (enqueue member_.actor_id wake false = WakeAdmission.Queued) "The member's wake queue is full."
            return ChannelReply.Triggered(channel, member_.handle)
        }

    let history (channel, after, limit) =
        result {
            let! _ = get channel
            let found = store.Read(channel, Some after, [], limit + 1)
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

    let createChannel kind title ttl members coordinator prepareMember =
        result {
            let members =
                if kind = ChannelKind.Group && List.isEmpty members then
                    [ ChannelMemberSpec.Human "user" ]
                else
                    members

            do! ChannelLimits.title title |> Result.map ignore
            let! ttl = ChannelLimits.ttl ttl
            let! coordinator = traverseOption (ChannelLimits.coordinator kind) coordinator

            do!
                check
                    (members.Length <= ChannelLimits.maximumMembers
                     && (kind <> ChannelKind.Dm || members.Length = 2))
                    "A group allows up to 16 members and a DM requires two."

            let! (prepared: PreparedChannelMember list) = traverse prepareMember members

            let validateCoordinator () =
                coordinator
                |> traverseOption (fun handle ->
                    result {
                        let! member_ = ChannelRouting.coordinatorMember (prepared |> List.map _.memberInfo) handle

                        let openMember =
                            prepared
                            |> List.exists (function
                                | NewSession(candidate, _) -> candidate = member_
                                | ExistingMember candidate -> candidate = member_ && live candidate.actor_id)

                        do! check openMember "The coordinator must be an unmuted, open Session member."
                        return member_.handle
                    })

            let existing () =
                validateCoordinator () |> Result.map (fun _ -> [])

            let! committed =
                newMembers existing prepared (fun additions ->
                    result {
                        let! coordinator = validateCoordinator ()
                        return store.Create(kind, title, ttl, additions, coordinator)
                    })

            return lock gate (fun () -> ChannelReply.Created(publishSnapshot committed))
        }

    let addMember channel spec prepareMember =
        result {
            let! entry = prepareMember spec

            let existing () =
                result {
                    let! row = get channel

                    let capacity =
                        if row.kind = ChannelKind.Dm then
                            2
                        else
                            ChannelLimits.maximumMembers

                    do! check (row.members.Length < capacity) "The channel is full."
                    return row.members
                }

            let! committed =
                newMembers existing [ entry ] (fun additions ->
                    result {
                        let! row = get channel
                        return store.Add(row, List.exactlyOne additions)
                    })

            return lock gate (fun () -> ChannelReply.MemberAdded(publishSnapshot committed))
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
                let settle =
                    match event with
                    | ChannelMemberEvent.Delta _ -> false
                    | _ -> true

                match event, activeTurn settle session with
                | ChannelMemberEvent.Input receipt, Some turn when receipt = turn.receipt ->
                    if not (ChannelTurnState.attached turn.state) then
                        if ChannelTurnState.visible turn.state then
                            store.Seen(turn.wake.channel, session, turn.seenThrough)

                        turn.state <- ChannelTurnState.attach turn.state
                | ChannelMemberEvent.Input _, Some turn -> finish session turn
                | ChannelMemberEvent.Assistant(message, text), Some turn when ChannelTurnState.attached turn.state ->
                    turn.state <- ChannelTurnState.assistant (Option.map (fun text -> message, text) text) turn.state
                | ChannelMemberEvent.Notice, Some turn -> turn.state <- ChannelTurnState.assistant None turn.state
                | ChannelMemberEvent.Delta text, Some turn when ChannelTurnState.streams turn.state ->
                    let text = UnicodeText.prefixUtf8Bytes ChannelLimits.maximumContentBytes text
                    publish (Notification.ChannelDelta(turn.wake.channel, session, turn.handle, text))
                | _ -> ()

                match event with
                | ChannelMemberEvent.StateChanged ->
                    match driver.status session with
                    | Some { state = SessionRunState.Closed } -> clearSession session false
                    | status ->
                        if
                            status
                            |> Option.forall (fun state ->
                                not state.stepping && state.state <> SessionRunState.Waiting)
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

                let turn =
                    activeTurn true session
                    |> Option.filter (fun turn -> ChannelTurnState.attached turn.state)

                let! ownHandle =
                    primaryHandle session
                    |> ofOption "channel_send is available to open root Sessions."

                let! target = ChannelRouting.target target

                let! channel =
                    match target with
                    | ChannelTarget.Channel id -> get id
                    | ChannelTarget.Handle handle ->
                        result {

                            let matches =
                                store.FindHandle(handle, session) @ candidates handle
                                |> List.distinct
                                |> List.filter (fun other -> other <> session && (primaryHandle other).IsSome)

                            let! other = ChannelRouting.resolveHandle session matches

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

                let message = append channel sender relay text (ChannelRouting.mentions text)

                turn
                |> Option.filter (fun turn -> turn.wake.channel = channel.channel_id)
                |> Option.iter (fun turn -> turn.state <- ChannelTurnState.posted turn.state)

                return message
            })

    member _.Read(session, target: string, after, seqs, limit) =
        requestWhileRunning (fun () ->
            result {
                do! check ((primaryHandle session).IsSome) "channel_read is available to open root Sessions."
                do! check (target.StartsWith("#", StringComparison.Ordinal)) "The target must begin with #."
                let! channel = RequestChecks.identity "$.target" (target.Substring 1) |> Result.bind get

                let! _ =
                    ChannelRouting.findSession session channel
                    |> ofOption "The Session is not a channel member."

                return
                    match seqs with
                    | Some [] -> []
                    | _ -> store.Read(channel.channel_id, after, defaultArg seqs [], limit)
            })

    member _.Request(requestId, request, prepareMember) =
        match request with
        | ChannelRequest.Create(kind, title, ttl, members, coordinator) ->
            changeMembers (fun () -> createChannel kind title ttl members coordinator prepareMember)
        | ChannelRequest.AddMember(channel, spec) -> changeMembers (fun () -> addMember channel spec prepareMember)
        | ChannelRequest.List(after, limit) -> requestWhileRunning (fun () -> listChannels (after, limit))
        | ChannelRequest.Get channel -> requestWhileRunning (fun () -> findChannel channel)
        | ChannelRequest.Subscribe channel -> requestWhileRunning (fun () -> subscribe channel)
        | ChannelRequest.Update(channel, title, ttl, archived, coordinator) ->
            requestWhileRunning (fun () -> update (channel, title, ttl, archived, coordinator))
        | ChannelRequest.Delete channel -> requestWhileRunning (fun () -> deleteChannel channel)
        | ChannelRequest.RemoveMember(channel, handle) -> requestWhileRunning (fun () -> removeMember (channel, handle))
        | ChannelRequest.SetMuted(channel, handle, muted) ->
            requestWhileRunning (fun () -> setMuted (channel, handle, muted))
        | ChannelRequest.Post(channel, handle, content) ->
            requestWhileRunning (fun () -> postChannel requestId (channel, handle, content))
        | ChannelRequest.Trigger(channel, handle) -> requestWhileRunning (fun () -> trigger (channel, handle))
        | ChannelRequest.History(channel, after, limit) ->
            requestWhileRunning (fun () -> history (channel, after, limit))

    member _.HasReadyWork = lock gate hasReadyWork

    member _.TrySealIfDrained(hostBusy, seal) =
        // Waiting turns belong to Host once send has handed them over under this gate.
        lock gate (fun () -> not (hostBusy ()) && not (hasReadyWork ()) && seal ())

    member _.Stop() =
        lock gate (fun () ->
            shutdown.Cancel()

            match memberChanges with
            | MemberChanges.Idle -> Task.CompletedTask
            | MemberChanges.Active(_, completion) -> completion.Task :> Task)

    interface IDisposable with
        member this.Dispose() =
            this.Stop().GetAwaiter().GetResult()
            worker.GetAwaiter().GetResult()
            shutdown.Dispose()
            signal.Dispose()
