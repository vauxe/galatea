namespace Galatea.App.Backend

open System
open System.Text
open System.Text.Json
open System.Threading.Tasks
open Galatea.Agent
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow
open Galatea.App.Tools
open Galatea.Protocol

module internal ChannelTool =
    [<Literal>]
    let name = "room_send"

    let private wake (arguments: JsonElement) =
        match arguments.TryGetProperty "wake" with
        | false, _ -> Ok []
        | true, value when
            value.ValueKind = JsonValueKind.Array
            && value.GetArrayLength() <= RoomLimits.maximumMembers
            ->
            value.EnumerateArray()
            |> Seq.toList
            |> traverse (fun item ->
                StrictJson.decodeElement<string> item
                |> Result.bind (RequestChecks.identity "$.wake"))
        | _ -> Error "'wake' must contain up to 16 member IDs or handles."

    let create
        (send: SessionId -> MessageId -> string -> string -> string list -> Result<RoomMessage * bool, string>)
        : ToolAdapter =
        { spec =
            { name = name
              description =
                "Post to #<room_id>. Specify wake member IDs or handles to request replies. Pass wait: true to yield after at least one wake is accepted."
              schema =
                """{"type":"object","additionalProperties":false,"properties":{"target":{"type":"string"},"message":{"type":"string"},"wake":{"type":"array","maxItems":16,"items":{"type":"string"}},"wait":{"type":"boolean"}},"required":["target","message"]}""" }
          source = ToolSource.Local "Galatea"
          kind = ToolKind.Harness
          inlineWait = fun _ -> TimeSpan.FromSeconds 3.
          target = fun _ _ -> Ok Target.Nothing
          run =
            fun context arguments cancellation ->
                cancellation.ThrowIfCancellationRequested()

                result {
                    let! arguments = ToolJson.parseObject [ "target"; "message"; "wake"; "wait" ] arguments
                    let! target = ToolJson.requiredString arguments "target"
                    let! content = ToolJson.requiredString arguments "message"
                    let! targets = wake arguments
                    let! wait = ToolJson.optionalBool arguments "wait"
                    do! RoomLimits.content content
                    let! message, wakeAccepted = send context.session context.turn target content targets

                    if wait = Some true && wakeAccepted then
                        context.yieldTurn ()

                    return Outcome.Returned [ Part.Text $"Posted to #%s{message.room_id} (message %s{message.id})." ]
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

    let private format explicit limit (messages: RoomMessage list) =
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
              yield "No room messages found."
          yield! List.map snd included
          if included.Length < messages.Length then
              if explicit then
                  yield string<int> (messages.Length - included.Length) + " matching messages omitted."
              else
                  yield "next_after: " + string<int64> (List.last included |> fst) ]
        |> String.concat "\n\n"

    let rec private inlineParts text =
        // The host retains oversized text in a file. Keep the whole page and its cursor visible to the model.
        let head = UnicodeText.prefixUtf8Bytes RoomLimits.maximumContentBytes text

        [ yield Part.Text head
          if head.Length < text.Length then
              yield! inlineParts (text.Substring head.Length) ]

    let create
        (read: SessionId -> string -> int64 option -> int64 list option -> int -> Result<RoomMessage list, string>)
        : ToolAdapter =
        { spec =
            { name = "room_read"
              description = "Read room history after a cursor or by specific sequence numbers."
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
