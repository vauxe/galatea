namespace Galatea.App.Backend

open System
open System.Text
open System.Text.RegularExpressions
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow
open Galatea.Protocol

[<RequireQualifiedAccess>]
type internal ChannelTarget =
    | Channel of string
    | Handle of string

[<RequireQualifiedAccess>]
type internal WakeAdmission =
    | Queued
    | Coalesced
    | Full
    | Exhausted

module internal ChannelRouting =
    let private mention =
        Regex(@"(?<![\p{L}\p{N}_@-])@([a-zA-Z0-9][a-zA-Z0-9_-]{0,63})(?![\p{L}\p{N}_-])")

    let mentionsThrough length text =
        mention.Matches(text: string)
        |> Seq.filter (fun item -> item.Index + item.Length <= length)
        |> Seq.map (fun item -> item.Groups[1].Value.ToLowerInvariant())
        |> Seq.distinct
        |> Seq.toList

    let mentions (text: string) = mentionsThrough text.Length text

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

    let validateMembers (members: ChannelMember list) =
        let handles =
            members
            |> List.map (fun member_ -> member_.handle.ToLowerInvariant())
            |> Set.ofList

        let actors =
            members
            |> List.map (fun member_ -> member_.actor_kind, member_.actor_id)
            |> Set.ofList

        result {
            do! check (handles.Count = members.Length) "A channel cannot have duplicate handles."
            do! check (actors.Count = members.Length) "A channel cannot have duplicate members."
        }

    let coordinatorMember (members: ChannelMember list) handle =
        members
        |> List.tryFind (fun member_ -> sameHandle handle member_.handle && canWake member_)
        |> ofOption "The coordinator must be an unmuted, open Session member."

    let resolveHandle session candidates =
        match candidates |> List.distinct |> List.filter (fun other -> other <> session) with
        | [ other ] -> Ok other
        | [] -> Error "No other open root Session has that handle."
        | _ -> Error "That handle is ambiguous. Specify a channel ID."

    let target (value: string) =
        if value.StartsWith("#", StringComparison.Ordinal) then
            RequestChecks.identity "$.target" (value.Substring 1)
            |> Result.map ChannelTarget.Channel
        elif value.StartsWith("@", StringComparison.Ordinal) then
            CollaborationChecks.handle "$.target" (value.Substring 1)
            |> Result.map ChannelTarget.Handle
        else
            Error "The target must begin with @ or #."

    let admitWake coalesced charge remaining pending queue =
        if coalesced then WakeAdmission.Coalesced
        elif charge && remaining = 0 then WakeAdmission.Exhausted
        elif pending >= 256 || queue >= 32 then WakeAdmission.Full
        else WakeAdmission.Queued

    let coalesceCause left right =
        match left, right with
        | Some left, Some right -> Some(max left right)
        | _ -> None

[<RequireQualifiedAccess>]
type internal ReplyAudience =
    | Channel
    | Coordinator

[<RequireQualifiedAccess>]
type internal TurnReply =
    | Pending
    | Final of (string * string)
    | Posted

[<RequireQualifiedAccess>]
type internal TurnAttachment =
    | Pending
    | Attached

[<RequireQualifiedAccess>]
type internal ChannelTurnState =
    | Pending of ReplyAudience
    | Public of TurnReply
    | Private
    | Revoked of TurnAttachment

module internal ChannelTurnState =
    let attached =
        function
        | ChannelTurnState.Public _
        | ChannelTurnState.Private
        | ChannelTurnState.Revoked TurnAttachment.Attached -> true
        | _ -> false

    let visible =
        function
        | ChannelTurnState.Revoked _ -> false
        | _ -> true

    let attach =
        function
        | ChannelTurnState.Pending ReplyAudience.Channel -> ChannelTurnState.Public TurnReply.Pending
        | ChannelTurnState.Pending ReplyAudience.Coordinator -> ChannelTurnState.Private
        | ChannelTurnState.Revoked _ -> ChannelTurnState.Revoked TurnAttachment.Attached
        | state -> state

    let assistant text =
        function
        | ChannelTurnState.Public TurnReply.Posted as state -> state
        | ChannelTurnState.Public _ ->
            ChannelTurnState.Public(text |> Option.map TurnReply.Final |> Option.defaultValue TurnReply.Pending)
        | state -> state

    let posted =
        function
        | ChannelTurnState.Public _ -> ChannelTurnState.Public TurnReply.Posted
        | state -> state

    let revoke state =
        ChannelTurnState.Revoked(
            if attached state then
                TurnAttachment.Attached
            else
                TurnAttachment.Pending
        )

    let streams =
        function
        | ChannelTurnState.Public(TurnReply.Pending | TurnReply.Final _) -> true
        | _ -> false

    let reply =
        function
        | ChannelTurnState.Public(TurnReply.Final reply) -> Some reply
        | _ -> None

    let needsReply =
        function
        | ChannelTurnState.Pending ReplyAudience.Channel
        | ChannelTurnState.Public(TurnReply.Pending | TurnReply.Final _) -> true
        | _ -> false
