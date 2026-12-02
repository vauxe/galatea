namespace Galatea.App.Backend

open System
open System.Text
open System.Text.RegularExpressions
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow
open Galatea.Protocol

module internal ChannelRouting =
    let private mention =
        Regex(@"(?<![\p{L}\p{N}_@/.-])@([a-zA-Z0-9][a-zA-Z0-9_-]{0,63})(?![\p{L}\p{N}_/-]|\.[a-zA-Z0-9])")

    let mentioned (members: RoomMember list) (text: string) =
        mention.Matches text
        |> Seq.collect (fun hit ->
            let name = hit.Groups[1].Value

            if String.Equals(name, "all", StringComparison.OrdinalIgnoreCase) then
                members
            else
                members
                |> List.filter (fun member_ -> String.Equals(member_.handle, name, StringComparison.OrdinalIgnoreCase)))
        |> Seq.distinctBy _.member_id
        |> Seq.toList

    let sequential (members: RoomMember list) eligible lastSpeaker text =
        let start =
            lastSpeaker
            |> Option.bind (fun id -> members |> List.tryFindIndex (fun m -> m.member_id = id))
            |> Option.map ((+) 1)
            |> Option.defaultValue 0

        let before, after = List.splitAt start members
        let before, after = List.filter eligible before, List.filter eligible after

        mentioned (before @ after) text @ after @ before
        |> List.distinctBy _.member_id
        |> List.truncate 2


    let sameHandle left right =
        String.Equals(left, right, StringComparison.OrdinalIgnoreCase)

    let memberOf session handle chatOnly =
        { member_id = Guid.NewGuid().ToString("N")
          session_id = session
          handle = handle
          chat_only = chatOnly
          muted = false
          state = None
          pending_wakes = 0
          turn_active = None
          question = None }

    let findSession id (room: RoomSnapshot) =
        room.members |> List.tryFind (fun member_ -> member_.session_id = id)

    let findMember id (room: RoomSnapshot) =
        room.members |> List.tryFind (fun member_ -> member_.member_id = id)

    let validateMembers (members: RoomMember list) =
        result {
            let handles =
                members
                |> List.map (fun member_ -> member_.handle.ToLowerInvariant())
                |> Set.ofList

            let sessions = members |> List.map _.session_id |> Set.ofList
            do! check (handles.Count = members.Length) "A room cannot have duplicate handles."
            do! check (sessions.Count = members.Length) "A room cannot have duplicate Sessions."
        }

    let target (value: string) =
        if value.StartsWith("#", StringComparison.Ordinal) then
            RequestChecks.identity "$.target" (value.Substring 1)
        else
            Error "The target must be #<room_id>."

    let quote (message: RoomMessage) =
        let lines = message.content.ReplaceLineEndings("\n").Replace("\n", "\n> ")
        $"%s{message.handle} (%s{message.sender_kind.key}, %d{message.seq}):\n> %s{lines}"

    let maximumWakeMessages = 64
    let maximumReadBytes = 4L * RoomLimits.maximumContentBytes

    let input (room: RoomSnapshot) (member_: RoomMember) (messages: RoomMessage list) =
        let natural = room.mode = RoomMode.Banter || member_.chat_only

        let participants =
            room.members
            |> List.map (fun m ->
                if natural then
                    m.handle
                else
                    $"@%s{m.handle} (member_id %s{m.member_id})")
            |> String.concat ", "

        let header =
            if natural then
                $"You are %s{member_.handle} in %s{room.title}. Around the table: %s{participants}.\nContinue the conversation as %s{member_.handle}."
            else
                $"Room %s{room.title} (#%s{room.room_id}). You are @%s{member_.handle}. Members: %s{participants}.\nThe messages below are the unread timeline. Use room_read for earlier messages and room_send with explicit wake targets to ask members to respond. Your final text is posted here if you do not use room_send."

        let omission =
            if natural then
                "Earlier conversation omitted."
            else
                "Earlier unread room messages exceeded the input limit."

        let format (message: RoomMessage) =
            if natural then
                $"%s{message.handle}: %s{message.content}"
            else
                quote message

        let mutable remaining =
            int maximumReadBytes - Encoding.UTF8.GetByteCount(header + omission)

        let included =
            messages
            |> List.rev
            |> Seq.truncate maximumWakeMessages
            |> Seq.map format
            |> Seq.takeWhile (fun text ->
                remaining <- remaining - Encoding.UTF8.GetByteCount text - 2
                remaining >= 0)
            |> Seq.toList
            |> List.rev

        [ yield header
          if messages.Length > included.Length then
              yield omission
          yield! included ]
        |> String.concat (if natural then "\n" else "\n\n")

    let truncateReply session message (text: string) =
        if int64 (Encoding.UTF8.GetByteCount text) <= RoomLimits.maximumContentBytes then
            text
        else
            let suffix =
                $"\n\n[Truncated at 16 KiB; full reply in Session %s{session}, message %s{message}.]"

            let remaining =
                RoomLimits.maximumContentBytes - int64 (Encoding.UTF8.GetByteCount suffix)

            UnicodeText.prefixUtf8Bytes remaining text + suffix
