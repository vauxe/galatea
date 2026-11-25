namespace Galatea.App.Backend

open System
open System.Collections.Generic
open System.Text
open System.Text.Json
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
        let sessionPost = message.sender_kind = ChannelActorKind.Session

        let eligible =
            channel.members
            |> List.filter (fun member_ ->
                canWake member_ && (not sessionPost || member_.actor_id <> message.sender_id))

        let mentioned fanOut =
            eligible
            |> List.filter (fun member_ -> fanOut || mentions.Contains(member_.handle.ToLowerInvariant()))

        let all = mentions.Contains "all"

        match channel.kind, channel.coordinator with
        | ChannelKind.Dm, _ -> eligible
        | ChannelKind.Group, None -> mentioned (message.sender_kind = ChannelActorKind.Human && all)
        | ChannelKind.Group, Some coord ->
            let coordinator () =
                eligible |> List.filter (fun member_ -> sameHandle member_.handle coord)

            match message.sender_kind with
            | ChannelActorKind.Human ->
                match mentioned all with
                | [] -> coordinator ()
                | targets -> targets
            | ChannelActorKind.Session when sameHandle message.handle coord -> mentioned all
            | ChannelActorKind.Session -> coordinator ()
            | ChannelActorKind.System -> []

    let isCoordinator handle (channel: ChannelSnapshot) =
        channel.coordinator |> Option.exists (sameHandle handle)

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

    let quote (message: ChannelMessage) =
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
    let maximumReadBytes = 4L * ChannelLimits.maximumContentBytes

    let input (channel: ChannelSnapshot) (member_: ChannelMember) cause messages =
        let participants =
            channel.members
            |> List.map (fun participant ->
                let state =
                    if participant.muted then
                        " [muted]"
                    else
                        participant.state
                        |> Option.map (fun state -> " [" + state.key + "]")
                        |> Option.defaultValue ""

                "@" + participant.handle + " (" + participant.actor_kind.key + ")" + state)
            |> String.concat ", "

        let header =
            [ yield "Channel " + HostJson.serialize channel.title + " (#" + channel.channel_id + ")"
              match channel.kind, channel.coordinator with
              | ChannelKind.Dm, _ -> ()
              | ChannelKind.Group, None -> yield "Mode: peer"
              | ChannelKind.Group, Some coord -> yield "Mode: coordinator (@" + coord + ")"
              yield "You are @" + member_.handle + ". Members: " + participants
              match channel.coordinator with
              | Some coord when sameHandle member_.handle coord ->
                  yield "Backstage update from #" + channel.channel_id + "."

                  yield
                      "Your normal final assistant text goes only to the user in your main 1-on-1 Session. It is never posted automatically to this channel."

                  yield
                      "Use channel_send to post backstage. Pass wait: true to park this turn and wait for worker replies without sending text to the user. Use channel_read to inspect older messages or specific sequence numbers."
              | Some coord ->
                  yield
                      "You are @"
                      + member_.handle
                      + " working under coordinator @"
                      + coord
                      + ". Your final text goes to this channel and automatically returns to @"
                      + coord
                      + ". Keep private conversation, tool calls, and child work private."
              | None ->
                  yield
                      "Your final text goes to this channel. Keep private conversation, tool calls, and child work private."
              match cause with
              | Some seq -> yield "This wake follows channel message " + string<int64> seq + "."
              | None -> yield "The human requested a response from you." ]
            |> String.concat "\n\n"

        let omission = "\n\nEarlier unread channel messages exceeded the input limit."

        let mutable remaining =
            int maximumReadBytes - Encoding.UTF8.GetByteCount(header + omission)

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
      mutable cause: int64 option
      relay: Relay }

type private ChannelTurn =
    { wake: Wake
      handle: string
      receipt: string
      isCoordinator: bool
      mutable visible: bool
      mutable attached: bool
      mutable explicitPost: bool
      mutable finalText: string option }

[<RequireQualifiedAccess>]
type private WakeAdmission =
    | Queued
    | Coalesced
    | Full
    | Exhausted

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
          source = "Galatea"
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
          source = "Galatea"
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

    let systemMessage channel text =
        let message =
            store.Append(channel, ChannelActorKind.System, "system", "system", text, [])

        emit message
        message

    let notice channel text = systemMessage channel text |> ignore

    let live id =
        driver.status id
        |> Option.exists (fun state -> state.state <> SessionRunState.Closed)

    let enqueue session wake charge =
        let queue =
            match pending.TryGetValue session with
            | true, queue -> queue
            | _ -> Queue<Wake>()

        let existing =
            queue
            |> Seq.tryFind (fun entry -> entry.channel = wake.channel && obj.ReferenceEquals(entry.relay, wake.relay))

        match existing with
        | Some entry ->
            entry.cause <-
                match entry.cause, wake.cause with
                | Some left, Some right -> Some(max left right)
                | _ -> None

            WakeAdmission.Coalesced
        | None when charge && wake.relay.remaining = 0 -> WakeAdmission.Exhausted
        | None when pendingCount >= maxPending || queue.Count >= 32 -> WakeAdmission.Full
        | None ->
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

        let routing =
            { channel with
                members = channel.members |> List.filter (fun m -> live m.actor_id) }

        route channel relay message (ChannelRouting.targets routing message)
        publishCurrent channel.channel_id
        message

    let enabled (channel: ChannelSnapshot) =
        result {
            do! check (not channel.archived) "The channel is archived."
            do! check (channel.kind <> ChannelKind.Dm || channel.members.Length = 2) "A DM needs two members."
        }

    let finish session (turn: ChannelTurn) =
        turns.Remove session |> ignore

        if not turn.isCoordinator && turn.visible && not turn.explicitPost then
            match store.Get turn.wake.channel with
            | Some channel when Result.isOk (enabled channel) ->
                let reply =
                    if turn.attached then
                        turn.finalText
                        |> Option.map (UnicodeText.prefixUtf8Bytes ChannelLimits.maximumContentBytes)
                        |> Option.filter (String.IsNullOrWhiteSpace >> not)
                    else
                        None

                let published =
                    match reply, ChannelRouting.findSession session channel with
                    | Some text, Some sender when live session ->
                        append channel sender turn.wake.relay text |> ignore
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
                          isCoordinator = ChannelRouting.isCoordinator member_.handle channel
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

    let coordinatorMember (members: ChannelMember list) handle =
        members
        |> List.tryFind (fun member_ ->
            ChannelRouting.sameHandle handle member_.handle
            && ChannelRouting.canWake member_)
        |> ofOption "The coordinator must be an unmuted, open Session member."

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
                            let! member_ = coordinatorMember current.members handle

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

            return!
                requestWhileRunning (fun () ->
                    result {
                        let! coordinator =
                            coordinator
                            |> traverseOption (fun handle ->
                                result {
                                    let! member_ = coordinatorMember (prepared |> List.map _.memberInfo) handle

                                    let openMember =
                                        prepared
                                        |> List.exists (function
                                            | NewSession(candidate, _) -> candidate = member_
                                            | ExistingMember candidate ->
                                                candidate = member_ && live candidate.actor_id)

                                    do! check openMember "The coordinator must be an unmuted, open Session member."
                                    return member_.handle
                                })

                        let! additions = newMembers [] prepared

                        return
                            ChannelReply.Created(
                                store.Create(kind, title, ttl, additions, coordinator) |> publishSnapshot
                            )
                    })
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
                let settle =
                    match event with
                    | ChannelMemberEvent.Delta _ -> false
                    | _ -> true

                match event, activeTurn settle session with
                | ChannelMemberEvent.Input receipt, Some turn when receipt = turn.receipt -> turn.attached <- true
                | ChannelMemberEvent.Input _, Some turn -> finish session turn
                | ChannelMemberEvent.Assistant text, Some turn when turn.attached -> turn.finalText <- text
                | ChannelMemberEvent.Notice, Some turn -> turn.finalText <- None
                | ChannelMemberEvent.Delta text, Some turn when
                    turn.attached && turn.visible && not turn.explicitPost && not turn.isCoordinator
                    ->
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
                let turn = activeTurn true session |> Option.filter _.attached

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

    member _.Request(request, prepareMember) =
        match request with
        | ChannelRequest.Create(kind, title, ttl, members, coordinator) ->
            createChannel kind title ttl members coordinator prepareMember
        | ChannelRequest.AddMember(channel, spec) -> addMember channel spec prepareMember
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
