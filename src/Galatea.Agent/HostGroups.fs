namespace Galatea.Agent

open System.Text

module internal HostGroups =
    let bytes (s: string) = Encoding.UTF8.GetByteCount s

    let bounded maxBytes (text: string) =
        if bytes text <= maxBytes then
            text
        else
            let mutable used = 0
            let mutable length = 0
            let mutable runes = text.EnumerateRunes()

            while used <= maxBytes && runes.MoveNext() do
                used <- used + runes.Current.Utf8SequenceLength

                if used <= maxBytes then
                    length <- length + runes.Current.Utf16SequenceLength

            text.Substring(0, length)

    let finalText (SessionId sid) (MessageId mid) text =
        if bytes text <= Galatea.ContentLimits.maximumGroupContentBytes then
            text
        else
            let suffix = $"\n[Full reply in Session %s{sid}, message %s{mid}.]"

            bounded (Galatea.ContentLimits.maximumGroupContentBytes - bytes suffix) text
            + suffix

    [<NoEquality; NoComparison>]
    type Timeline =
        | Ready of (string * int64 * int64)
        | NeedsTriggerTail of (GroupMessageRecord list -> string * int64 * int64)

    let timeline
        (group: GroupRecord)
        (recipient: GroupMemberRecord)
        peerTrees
        (wake: GroupWake)
        (messages: GroupMessageRecord list)
        =
        let roster =
            group.members
            |> List.map (fun m ->
                let role = if m.isCoordinator then " (coordinator)" else ""

                let tree =
                    Map.tryFind m.sessionId peerTrees
                    |> Option.map (fun t -> $" (worktree %s{t})")
                    |> Option.defaultValue ""

                "@" + m.handle + role + tree)
            |> String.concat ", "

        let header = $"[Group: %s{group.title} | You: @%s{recipient.handle} | Members: "

        let footer seq =
            $"\n[More unread messages after #%d{seq}; use group_read to inspect.]"

        let line (m: GroupMessageRecord) =
            let handle = bounded 4096 m.handle
            $"[#%d{m.seq}] @%s{handle}: %s{m.content}"
        // Even an oversized roster must leave room for the first complete unread message.
        let reserved =
            match messages with
            | first :: rest ->
                1
                + bytes (line first)
                + (if rest.IsEmpty then
                       0
                   else
                       bytes (footer (max first.seq recipient.deliveredSeq)))
            | [] -> 64

        let fullHeader = header + roster + "]"

        let fitHeader reserved =
            if bytes fullHeader <= 65536 - reserved then
                fullHeader
            else
                bounded (65536 - reserved - bytes "…]") fullHeader + "…]"

        let header = fitHeader reserved

        let rec fit lines used count through remaining =
            match remaining with
            | [] -> String.concat "\n" (List.rev lines), through
            | (m: GroupMessageRecord) :: rest ->
                let line = line m
                let size = used + 1 + bytes line

                let next = max through m.seq

                if count < 64 && size + (if rest.IsEmpty then 0 else bytes (footer next)) <= 65536 then
                    fit (line :: lines) size (count + 1) next rest
                else
                    String.concat "\n" (List.rev lines) + footer through, through

        let unreadStart = recipient.deliveredSeq + 1L

        match messages, wake.kind with
        | [], GroupWakeKind.Continue ->
            Ready(header + "\nContinue the conversation.", unreadStart, recipient.deliveredSeq)
        | _ ->
            let prefix, through =
                fit [ header ] (bytes header) 0 recipient.deliveredSeq messages

            if through >= wake.triggerSeq then
                Ready(prefix, unreadStart, through)
            else
                let omission first =
                    $"[Unread messages #%d{recipient.deliveredSeq + 1L}..#%d{first - 1L} omitted; use group_read(after=%d{recipient.deliveredSeq}) to inspect.]"

                let trailing =
                    if group.latestSeq > wake.triggerSeq then
                        footer wake.triggerSeq
                    else
                        ""

                NeedsTriggerTail(fun tail ->
                    let trigger = List.head tail

                    let reserved =
                        bytes (omission trigger.seq) + bytes (line trigger) + bytes trailing + 2

                    let header = fitHeader reserved

                    let rec prepend used first lines remaining =
                        match remaining with
                        | m :: rest ->
                            let entry = line m
                            let size = used + 1 + bytes entry

                            if size + bytes (omission m.seq) <= 65536 then
                                prepend size m.seq (entry :: lines) rest
                            else
                                first, lines
                        | [] -> first, lines

                    let first, lines = prepend (bytes header + 1 + bytes trailing) trigger.seq [] tail
                    String.concat "\n" (header :: omission first :: lines) + trailing, first, trigger.seq)
