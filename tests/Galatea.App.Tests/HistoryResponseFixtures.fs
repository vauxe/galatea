module Galatea.App.HistoryResponseFixtures

open System.Text.Json
open Galatea.Protocol

// Record builders: the host sends stored messages and tasks; the client derives display items from them.

let private message session id parent sequence body : MessageSnapshot =
    {
        session = session
        id = id
        parent = parent
        sequence = sequence
        body = body
    }

let textPart = HistoryPart.Text

let private textParts text =
    let parts = if text = "" then [] else [ textPart text ]

    {
        parts = parts
        part_count = parts.Length
        complete = true
    }

let private input session id parent sequence source text =
    message session id parent sequence (MessageContent.Input(source, textParts text, false))

/// User input; its display item is `input:<id>`.
let user session id parent sequence text =
    input session id parent sequence InputSource.User text

let queuedUser session id sequence text =
    message session id None sequence (MessageContent.Input(InputSource.User, textParts text, true))

let call id name arguments : CallRecord =
    {
        id = id
        name = name
        arguments = arguments
        arguments_complete = true
        subject = None
    }

/// A model turn after message `after`; its text item is `stream:<after>` and each call item is `call:<id>/<call>`.
let assistant session id (after: string option) sequence text (calls: CallRecord list) =
    message session id after sequence (MessageContent.Assistant(textParts text, None, calls))

let outcome kind text : OutcomeRecord =
    {
        kind = kind
        text = text
        complete = true
        diff = None
        summary = None
    }

let finished session id parent sequence callId (result: OutcomeRecord) =
    message session id parent sequence (MessageContent.Result(callId, ToolReply.Finished result))

let started session id parent sequence callId task =
    message session id parent sequence (MessageContent.Result(callId, ToolReply.Started task))

let notice session id parent sequence text =
    message session id parent sequence (MessageContent.Notice { text = text; complete = true })

let task session id callId name state : TaskSnapshot =
    let result =
        match state with
        | TaskRunState.Done outcome -> Some outcome.text
        | _ -> None

    {
        session = session
        id = id
        call_id = callId
        name = name
        arguments = "{}"
        state = state
        facts = None
        started_at_ms = Some 0L
        summary =
            {
                action = name
                subject = None
                outcome = result
            }
    }

/// The stored reply of the model step after `after`, as a live notification.
let reply session after sequence text =
    ServerFrame.Event(HostEvent.Message(assistant session ("m-" + after) (Some after) sequence text []))

let page (messages: MessageSnapshot list) (tasks: TaskSnapshot list) (cursor: string option) =
    HistoryReply.Conversation
        {
            snapshot = None
            messages = messages
            tasks = tasks
            cursor = cursor
        }

let private stringMember (item: JsonElement) (name: string) =
    match item.TryGetProperty name with
    | true, value when value.ValueKind = JsonValueKind.String -> value.GetString() |> Option.ofObj
    | _ -> None

let private int64Member (item: JsonElement) (name: string) =
    match item.TryGetProperty name with
    | true, value when value.ValueKind = JsonValueKind.Number -> Some(value.GetInt64())
    | _ -> None

/// Converts a compact display-item fixture to the records that derive an item with the same ID: `input:<id>` is
/// user input, `stream:<after>` a model turn, and `call:<assistant>/<call>` a tool call.
let rec private recordsOf session (item: JsonElement) =
    let complete = stringMember item "availability" <> Some "chunked"

    // Explicit parts replace the text part the item's text would produce.
    let parts =
        match item.TryGetProperty "parts" with
        | true, value when value.ValueKind = JsonValueKind.Array ->
            value.EnumerateArray()
            |> Seq.map (fun part ->
                let bytes = int64Member part "byte_length" |> Option.filter ((<>) 0L)

                match stringMember part "kind" with
                | Some "text" -> HistoryPart.Text(defaultArg (stringMember part "text") "")
                | Some "reference" ->
                    HistoryPart.Saved(
                        defaultArg (stringMember part "digest") "",
                        defaultArg (stringMember part "preview") "",
                        bytes
                    )
                | Some "media" ->
                    HistoryPart.Image(
                        defaultArg (stringMember part "digest") "",
                        defaultArg (stringMember part "media_type") "",
                        bytes
                    )
                | _ -> failwith "Unknown display fixture part.")
            |> Seq.toList
            |> Some
        | _ -> None

    let messages, tasks = recordsOfItem session item

    let preview (content: PartsPreview) =
        match parts with
        | Some values ->
            {
                parts = values
                part_count = values.Length
                complete = complete
            }
        | None -> { content with complete = complete }

    messages
    |> List.map (fun message ->
        let body =
            match message.body with
            | MessageContent.Input(source, content, queued) -> MessageContent.Input(source, preview content, queued)
            | MessageContent.Assistant(content, reasoning, calls) ->
                MessageContent.Assistant(preview content, reasoning, calls)
            | MessageContent.Notice text -> MessageContent.Notice { text with complete = complete }
            | body -> body

        { message with body = body }),
    tasks

and private recordsOfItem session (item: JsonElement) =
    let id = stringMember item "id" |> Option.defaultValue ""
    let text = stringMember item "text" |> Option.defaultValue ""
    let sequence = int64Member item "sequence" |> Option.defaultValue 0L
    let kind = stringMember item "kind" |> Option.defaultValue "assistant"

    if id.StartsWith "input:" then
        let messageId = id.Substring "input:".Length

        match kind with
        | "notice" -> [ notice session messageId None sequence text ], []
        | "message" ->
            [
                input session messageId None sequence (InputSource.Peer(OriginKind.Session, "child")) text
            ],
            []
        | "context" -> [ input session messageId None sequence (InputSource.System "context") text ], []
        | _ -> [ user session messageId None sequence text ], []
    elif id.StartsWith "stream:" && id.EndsWith ":reasoning" then
        let after =
            id.Substring("stream:".Length, id.Length - "stream:".Length - ":reasoning".Length)

        [
            message session ("m-" + after) (Some after) sequence (MessageContent.Assistant(textParts "", Some text, []))
        ],
        []
    elif id.StartsWith "stream:" then
        let after = id.Substring "stream:".Length
        [ assistant session ("m-" + after) (Some after) sequence text [] ], []
    elif id.StartsWith "call:" && id.Contains '/' then
        let key = id.Substring "call:".Length
        let slash = key.IndexOf '/'
        let assistantId, callId = key.Substring(0, slash), key.Substring(slash + 1)

        let name =
            stringMember item "tool"
            |> Option.orElse (stringMember item "label")
            |> Option.defaultValue "tool"

        [
            assistant session assistantId None sequence "" [ call callId name "{}" ]
            finished
                session
                (assistantId + "-result")
                (Some assistantId)
                sequence
                callId
                (outcome OutcomeKind.Returned text)
        ],
        []
    else
        failwithf "Fixture item %s has no record form; build its records directly." id

/// Compact conversation fixtures name display items, which convert to the records that derive them.
let notification session (id, data: JsonElement) =
    if data.TryGetProperty "entries" |> fst then

        let messages, tasks =
            data.GetProperty("entries").EnumerateArray()
            |> Seq.map (recordsOf session)
            |> Seq.toList
            |> List.unzip

        // A turn's reasoning and text entries are one stored message.
        let messages =
            List.concat messages
            |> List.groupBy _.id
            |> List.map (fun (_, group) ->
                group
                |> List.reduce (fun first next ->
                    match first.body, next.body with
                    | MessageContent.Assistant(earlier, earlierReasoning, _),
                      MessageContent.Assistant(later, laterReasoning, calls) ->
                        let content = if later.parts.IsEmpty then earlier else later

                        { first with
                            body =
                                MessageContent.Assistant(
                                    content,
                                    Option.orElse earlierReasoning laterReasoning,
                                    calls
                                )
                            sequence = max first.sequence next.sequence
                        }
                    | _ -> next))

        let cursor = stringMember data "cursor"

        let snapshot = int64Member data "snapshot"

        ServerFrame.Reply(
            HostReply.History(
                id,
                session,
                HistoryReply.Conversation
                    {
                        snapshot = snapshot
                        messages = messages
                        tasks = List.concat tasks
                        cursor = cursor
                    }
            )
        )
    else
        let reply =
            if data.TryGetProperty "field" |> fst then
                (TestJson.decode ProtocolCodecs.recordTextSlice) data
                |> Result.map HistoryReply.RecordText
            else
                (TestJson.decode ProtocolCodecs.conversationPage) data
                |> Result.map HistoryReply.Conversation

        match reply with
        | Ok reply -> ServerFrame.Reply(HostReply.History(id, session, reply))
        | Error error ->
            ServerFrame.Problem
                {
                    owner = ProblemOwner.Request id
                    code = ProblemCode.Refused
                    text = error
                }
