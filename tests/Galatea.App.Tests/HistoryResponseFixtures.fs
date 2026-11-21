module Galatea.App.HistoryResponseFixtures

open System.Text.Json
open System.Text.Json.Nodes
open Galatea.Protocol

/// A complete wire item whose optional members are absent; `extra` adds members such as `,"record":"r"`.
let itemText (id: string) (extra: string) =
    "{\"id\":\""
    + id
    + "\",\"session\":\"s\",\"sequence\":0,\"recorded_at_ms\":0,\"kind\":\"assistant\",\"label\":\"\",\"parts\":[],\"part_count\":0,\"availability\":\"exact\""
    + extra
    + "}"

/// The host writes `session`, `sequence`, `recorded_at_ms`, `kind`, `label`, `parts`, `part_count`, and
/// `availability` on every item; compact fixtures leave them out.
let private withItemMembers (data: JsonElement) =
    let node = (JsonNode.Parse(data.GetRawText()) |> nonNull).AsObject()

    for item in (nonNull node["entries"]).AsArray() do
        let item = (nonNull item).AsObject()

        let count =
            match item["parts"] with
            | :? JsonArray as parts -> parts.Count
            | _ -> 0

        let defaults =
            (JsonNode.Parse(
                "{\"session\":\"\",\"sequence\":0,\"recorded_at_ms\":0,\"kind\":\"assistant\",\"label\":\"\",\"parts\":[],\"part_count\":"
                + string count
                + ",\"availability\":\"exact\"}"
             )
             |> nonNull)
                .AsObject()

        for field in defaults do
            if not (item.ContainsKey field.Key) then
                item[field.Key] <- (nonNull field.Value).DeepClone()

    JsonSerializer.SerializeToElement node

// Record builders: the host sends stored messages and tasks; the client derives display items from them.

let message session id parent sequence kind : MessageSnapshot =
    { session = session
      id = id
      parent = parent
      sequence = sequence
      at_ms = 0L
      queued = false
      kind = kind
      source = None
      parts = []
      part_count = 0
      text = None
      reasoning = None
      tool_calls = []
      model = None
      call_id = None
      outcome = None
      task = None
      complete = true }

let textPart text : HistoryPart =
    { kind = ContentPartKind.Text
      text = Some text
      digest = None
      media_type = None
      byte_length = None
      preview = None }

let private withText (text: string) (record: MessageSnapshot) =
    if text = "" then
        record
    else
        { record with
            parts = [ textPart text ]
            part_count = 1 }

/// User input; its display item is `input:<id>`.
let user session id parent sequence text =
    { message session id parent sequence MessageKind.Input with
        source = Some "user" }
    |> withText text

let call id name arguments : CallRecord =
    { id = id
      name = name
      arguments = arguments
      arguments_complete = true
      subject = None }

/// A model turn after message `after`; its text item is `stream:<after>` and each call item is `call:<id>/<call>`.
let assistant session id (after: string option) sequence text (calls: CallRecord list) =
    { message session id after sequence MessageKind.Assistant with
        model = Some "fake"
        tool_calls = calls }
    |> withText text

let outcome kind text : OutcomeRecord =
    { kind = kind; text = text; parts = [] }

let finished session id parent sequence callId (result: OutcomeRecord) =
    { message session id parent sequence MessageKind.Result with
        call_id = Some callId
        outcome = Some result }

let started session id parent sequence callId task =
    { message session id parent sequence MessageKind.Result with
        call_id = Some callId
        task = Some task }

let notice session id parent sequence text =
    { message session id parent sequence MessageKind.Notice with
        text = Some text }

let task session id callId name state (result: OutcomeRecord option) : TaskSnapshot =
    { session = session
      id = id
      call_id = callId
      name = name
      arguments = "{}"
      state = state
      outcome = result
      output = "tasks/" + id + ".out"
      started_at_ms = Some 0L
      finished_at_ms = None
      summary =
        { action = name
          subject = None
          outcome = result |> Option.map _.text
          detail = None } }

/// The stored reply of the model step after `after`, as a live notification.
let reply session after sequence text =
    Notification.Message(assistant session ("m-" + after) (Some after) sequence text [])

let page (messages: MessageSnapshot list) (tasks: TaskSnapshot list) (cursor: string option) =
    HistoryReply.Conversation
        { snapshot = None
          messages = messages
          tasks = tasks
          cursor = cursor }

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
                let node = (JsonNode.Parse(part.GetRawText()) |> nonNull).AsObject()

                for name in [ "text"; "digest"; "media_type"; "preview" ] do
                    match node[name] with
                    | :? JsonValue as text when text.ToString() = "" -> node.Remove name |> ignore
                    | _ -> ()

                match node["byte_length"] with
                | :? JsonValue as length when length.ToString() = "0" -> node.Remove "byte_length" |> ignore
                | _ -> ()

                JsonSerializer.Deserialize<HistoryPart>(node, HostJson.options) |> nonNull)
            |> Seq.toList
            |> Some
        | _ -> None

    let messages, tasks = recordsOfItem session item

    messages
    |> List.map (fun (message: MessageSnapshot) ->
        let message = { message with complete = complete }

        match parts with
        | Some parts when message.kind <> MessageKind.Result ->
            { message with
                parts = parts
                part_count = parts.Length }
        | _ -> message),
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
            [ { user session messageId None sequence text with
                  source = Some "agent:child" } ],
            []
        | "context" ->
            [ { user session messageId None sequence text with
                  source = Some "harness:context" } ],
            []
        | _ -> [ user session messageId None sequence text ], []
    elif id.StartsWith "stream:" && id.EndsWith ":reasoning" then
        let after =
            id.Substring("stream:".Length, id.Length - "stream:".Length - ":reasoning".Length)

        [ { assistant session ("m-" + after) (Some after) sequence "" [] with
              reasoning = Some text } ],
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

        [ assistant session assistantId None sequence "" [ call callId name "{}" ]
          finished
              session
              (assistantId + "-result")
              (Some assistantId)
              sequence
              callId
              (outcome OutcomeKind.Returned text) ],
        []
    else
        failwithf "Fixture item %s has no record form; build its records directly." id

/// Compact fixture bodies pass through the production response decoder. Conversation fixtures name display items,
/// which convert to the records that derive them.
let notification (id, data: JsonElement) =
    if data.TryGetProperty "entries" |> fst then
        let session = "s"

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
                    { first with
                        parts = if next.parts.IsEmpty then first.parts else next.parts
                        part_count = max first.part_count next.part_count
                        reasoning = next.reasoning |> Option.orElse first.reasoning
                        sequence = max first.sequence next.sequence }))

        let cursor = stringMember data "cursor"

        let snapshot = int64Member data "snapshot"

        Notification.History(
            id,
            HistoryReply.Conversation
                { snapshot = snapshot
                  messages = messages
                  tasks = List.concat tasks
                  cursor = cursor }
        )
    else
        let view =
            if data.TryGetProperty "digest" |> fst then "content_bytes"
            elif data.TryGetProperty "field" |> fst then "record_text"
            else "conversation"

        match HistoryReply.decode view data with
        | Ok reply -> Notification.History(id, reply)
        | Error error ->
            Notification.Problem
                { id = Some id
                  session = None
                  code = ProblemCode.Refused
                  text = error }
