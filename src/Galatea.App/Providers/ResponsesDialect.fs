namespace Galatea.App.Providers

open System
open System.Text.Json
open System.Text.Json.Nodes
open Galatea.Agent
open Galatea.App
open Galatea.App.ProviderJson
open Galatea.App.Providers.JsonWrite
open Galatea.App.ResultWorkflow

/// OpenAI Responses, ChatGPT plan, and DeepSeek Responses requests and streams.
/// Native data: the turn's replayable output items in output order.
module internal ResponsesDialect =
    /// A completed response identity and its output items, the baseline for WebSocket continuation.
    type Continuation = string * string list

    let private replayable (item: JsonElement) =
        item.ValueKind = JsonValueKind.Object
        && match Json.field "id" item with
           | None -> true
           | Some id -> id.ValueKind = JsonValueKind.String || id.ValueKind = JsonValueKind.Null

    let private isSubscription (model: RequestModel) =
        ProviderKind.isSubscription model.configuration.kind

    let private isDeepSeek (model: RequestModel) =
        model.configuration.kind = ProviderKind.DeepSeekResponses

    /// Only completed responses whose items are all replayable establish a continuation.
    let continuation (response: JsonElement) : Continuation option =
        match Json.peekText "status" response, Json.peekText "id" response, Json.items "output" response with
        | Some "completed", Some id, Ok output when not (String.IsNullOrWhiteSpace id) && List.forall replayable output ->
            Some(id, output |> List.map _.GetRawText())
        | _ -> None

    let private content (model: RequestModel) (blocks: Block list) : JsonNode =
        if Blocks.hasImage blocks then
            let detail =
                if snd (ModelCapabilities.image model.configuration model.model) then
                    "original"
                else
                    "high"

            blocks
            |> List.map (fun block ->
                match block with
                | Block.Text value -> node [ "type", text "input_text"; "text", text value ] :> JsonNode
                | Block.Image(mediaType, data) ->
                    node
                        [ "type", text "input_image"
                          "image_url", text (Blocks.dataUrl mediaType data)
                          "detail", text detail ])
            |> array
        else
            text (Blocks.joinedText blocks)

    let private call (model: RequestModel) (value: ToolCall) : JsonNode =
        node
            [ "type", text "function_call"
              if isSubscription model then
                  "namespace", text "functions"
              "call_id", text value.id
              "name", text value.name
              "arguments", text value.arguments ]

    /// The input items one stored message contributes.
    let private items (model: RequestModel) images (message: Message) : JsonNode list =
        match message.body with
        | MessageBody.Input _
        | MessageBody.Summary _
        | MessageBody.Notice _ ->
            Blocks.ofInput model images message.session message.body
            |> Option.map (fun blocks -> [ node [ "role", text "user"; "content", content model blocks ] :> JsonNode ])
            |> Option.defaultValue []
        | MessageBody.Result(callId, reply) ->
            [ node
                  [ "type", text "function_call_output"
                    "call_id", text callId
                    "output", content model (Blocks.ofReply model images message.session reply) ] ]
        | MessageBody.Assistant turn ->
            match Native.matching model turn.native with
            | Some(NativeData.ResponsesItems saved) -> saved |> List.map (fun raw -> JsonNode.Parse raw |> nonNull)
            | Some(NativeData.MessagesContent _)
            | Some(NativeData.ChatReasoning _)
            | None ->
                let visible = Presentation.assistantText turn.parts

                [ if visible <> "" then
                      node [ "role", text "assistant"; "content", text visible ] :> JsonNode
                  yield! turn.calls |> List.map (call model) ]

    /// Session identity for prompt caching, prefix item identities, and WebSocket connections.
    let session (request: ModelRequest) =
        request.messages
        |> List.tryLast
        |> Option.map (fun message ->
            let (SessionId id) = message.session
            id)
        |> Option.defaultValue ""

    let render (model: RequestModel) (images: Images) (request: ModelRequest) =
        let deepSeek = isDeepSeek model
        let subscription = isSubscription model
        let key = session request

        let tools =
            request.tools
            |> List.map (fun tool ->
                let schema = JsonNode.Parse tool.schema

                node
                    [ "type", text "function"
                      "name", text tool.name
                      "description", text tool.description
                      "parameters", schema
                      "strict", boolean (not deepSeek && supportsStrict ProviderDialect.Responses schema) ]
                :> JsonNode)

        let prefixId kind (value: string) =
            text (kind + "_" + Digest.hex (key + "\n" + value))

        let declarations () =
            array
                [ node
                      [ "type", text "namespace"
                        "name", text "functions"
                        "description", text ""
                        "tools", array tools ] ]

        let prefix: JsonNode list =
            [ if subscription && not tools.IsEmpty then
                  let declared = declarations ()

                  node
                      [ "type", text "additional_tools"
                        "id", prefixId "at" (declared.ToJsonString())
                        "role", text "developer"
                        "tools", declared ]
              if not deepSeek && not (String.IsNullOrEmpty request.instructions) then
                  node
                      [ "type", text "message"
                        "id", prefixId "msg" request.instructions
                        "role", text "developer"
                        "content", array [ node [ "type", text "input_text"; "text", text request.instructions ] ] ] ]

        let input = prefix @ (request.messages |> List.collect (items model images))

        let reasoning =
            [ match model.effort with
              | Some effort -> "effort", text effort
              | None -> ()
              if not deepSeek then
                  "summary", text "auto" ]

        (node
            [ "model", text model.model
              "input", array input
              "stream", boolean true
              "tool_choice", text "auto"
              if not deepSeek then
                  "store", boolean false
                  "parallel_tool_calls", boolean true
                  // The API limits cache keys to 64 characters; a SHA-256 hex digest is exactly 64.
                  "prompt_cache_key", text (Digest.hex key)
                  "include", array [ text "reasoning.encrypted_content" ]
              if not subscription then
                  "tools", array tools
                  "max_output_tokens", number model.configuration.maxOutputTokens
              if deepSeek then
                  "instructions", text request.instructions
              if not reasoning.IsEmpty then
                  "reasoning", node reasoning ])
            .ToJsonString()

    /// `input_tokens` counts all input tokens, including cached ones.
    let usage root =
        match Json.present "usage" root with
        | Some value ->
            let detail name =
                Json.present "input_tokens_details" value
                |> Option.bind (Json.count name)
                |> Option.defaultValue 0L

            { input = Json.count "input_tokens" value |> Option.defaultValue 0L
              output = Json.count "output_tokens" value |> Option.defaultValue 0L
              cacheRead = detail "cached_tokens"
              cacheWrite = detail "cache_write_tokens" }
        | None -> Usage.zero

    /// What one output item contributes to the turn.
    [<RequireQualifiedAccess>]
    type private Contribution =
        | Message of texts: string list * raw: string option
        | Call of id: string * name: string * arguments: string * raw: string option
        | Reasoning of summaries: string list * raw: string option
        | Rejected of reason: string
        | Ignored

    type private Accumulated =
        { parts: string list
          calls: Calls
          summaries: string list
          native: string list }

    let private contribution (model: RequestModel) (item: JsonElement) =
        let raw = if replayable item then Some(item.GetRawText()) else None

        result {
            let! kind = Json.text "type" item

            match kind with
            | "message" ->
                let! parts = Json.items "content" item

                let! texts =
                    parts
                    |> Json.traverse (fun part ->
                        result {
                            let! partKind = Json.text "type" part

                            match partKind with
                            | "output_text" -> return! Json.text "text" part |> Result.map Some
                            | "refusal" -> return! Json.text "refusal" part |> Result.map Some
                            | _ -> return None
                        })

                return Contribution.Message(List.choose id texts, raw)
            | "function_call" ->
                let! ns = Json.optText "namespace" item
                let! status = Json.optText "status" item

                match ns, status with
                | Some value, _ when not (isSubscription model && value = "functions") ->
                    return Contribution.Rejected "the call uses an unsupported tool namespace."
                | _, Some("in_progress" | "incomplete") -> return Contribution.Rejected "the call was incomplete."
                | _ ->
                    let! callId = Json.text "call_id" item
                    let! name = Json.text "name" item
                    let! arguments = Json.text "arguments" item
                    return Contribution.Call(callId, name, arguments, raw)
            | "reasoning" ->
                let deepSeek = isDeepSeek model
                let! parts = Json.optItems (if deepSeek then "content" else "summary") item

                let! summaries =
                    parts
                    |> Json.traverse (fun part ->
                        result {
                            let! partKind = Json.text "type" part

                            match partKind with
                            | "summary_text" -> return! Json.text "text" part |> Result.map Some
                            | "reasoning_text" when deepSeek -> return! Json.text "text" part |> Result.map Some
                            | _ -> return None
                        })

                return Contribution.Reasoning(List.choose id summaries, raw)
            | _ -> return Contribution.Ignored
        }
        |> Result.defaultWith (fun failure ->
            Contribution.Rejected $"a malformed output item was discarded (%s{failure.message})")

    let private accumulate (acc: Accumulated) contribution =
        let keep raw native = Option.toList raw @ native

        match contribution with
        | Contribution.Message(texts, raw) ->
            { acc with
                parts = List.rev texts @ acc.parts
                native = keep raw acc.native }
        | Contribution.Call(id, name, arguments, raw) ->
            match Calls.add id name arguments acc.calls with
            | calls, true ->
                { acc with
                    calls = calls
                    native = keep raw acc.native }
            | calls, false -> { acc with calls = calls }
        | Contribution.Reasoning(summaries, raw) ->
            { acc with
                summaries = List.rev summaries @ acc.summaries
                native = keep raw acc.native }
        | Contribution.Rejected reason ->
            { acc with
                calls = Calls.reject reason acc.calls }
        | Contribution.Ignored -> acc

    let private stopReason (calls: ToolCall list) (status: string option) (reason: string option) =
        match status, reason with
        | Some "completed", _ when calls.IsEmpty -> Ok StopReason.Natural
        | Some "completed", _ -> Ok StopReason.ToolUse
        | Some "incomplete", Some "max_output_tokens" -> Ok StopReason.OutputLimit
        | Some "incomplete", Some other -> Ok(StopReason.Other other)
        | Some "incomplete", None -> Ok(StopReason.Other "incomplete")
        | _ -> Error(Fault.malformed "Response is not terminal.")

    /// Decodes a terminal response object into a turn.
    let decode (model: RequestModel) (streamedReasoning: string) (root: JsonElement) =
        result {
            do! Failures.check root
            let! output = Json.items "output" root

            let acc =
                output
                |> List.map (contribution model)
                |> List.fold
                    accumulate
                    { parts = []
                      calls = Calls.empty
                      summaries = []
                      native = [] }

            let calls = Calls.toList acc.calls

            let reason =
                Json.present "incomplete_details" root |> Option.bind (Json.peekText "reason")

            let! stop = stopReason calls (Json.peekText "status" root) reason

            return
                { model = model.model
                  parts = (List.rev acc.parts |> List.map Part.Text) @ Calls.notes acc.calls
                  calls = calls
                  reasoning =
                    Presentation.visibleReasoning (List.rev acc.summaries)
                    |> Option.orElseWith (fun () -> Presentation.visibleReasoning [ streamedReasoning ])
                  native =
                    match acc.native with
                    | [] -> None
                    | values -> Some(Native.encode model (NativeData.ResponsesItems(List.rev values)))
                  usage = usage root
                  stop = stop }
        }

    /// Stream state. `summary` holds reasoning deltas newest first.
    type State =
        { completed: Map<int, JsonElement>
          summary: string list
          terminal: (AssistantTurn * Continuation option) option }

    let initial =
        { completed = Map.empty
          summary = []
          terminal = None }

    let isTerminal state = state.terminal.IsSome

    /// Assembles the terminal response from its metadata and the completed item events.
    let private assemble (state: State) terminalEvent (response: JsonElement) =
        result {
            let! output = Json.optItems "output" response

            let assembled =
                state.completed
                |> Map.fold (fun items index item -> Map.add index item items) (output |> List.indexed |> Map.ofList)

            do!
                Json.check
                    (assembled
                     |> Map.toList
                     |> List.mapi (fun index (key, _) -> index = key)
                     |> List.forall id)
                    "Response output has missing items."

            let root = objectNode response

            root["output"] <-
                assembled
                |> Map.toList
                |> List.map (snd >> JsonSerializer.SerializeToNode >> nonNull)
                |> array

            if isNull root["status"] then
                root["status"] <-
                    text (
                        if terminalEvent = "response.completed" then
                            "completed"
                        else
                            "incomplete"
                    )

            return Json.element root
        }

    let private subscriptionTerminal (model: RequestModel) terminalEvent (response: JsonElement) =
        if not (isSubscription model) then
            Ok()
        elif terminalEvent <> "response.completed" then
            Error(Fault.malformed "ChatGPT plan inference was incomplete; no completed response was received.")
        elif Json.peekText "status" response |> Option.exists ((<>) "completed") then
            Error(Fault.malformed "ChatGPT completion event has a conflicting status.")
        else
            Ok()

    /// Applies one stream event.
    let step (model: RequestModel) (state: State) (event: JsonElement) =
        result {
            if (Json.field "output" event).IsSome then
                do!
                    Json.check
                        (not (isSubscription model))
                        "ChatGPT plan requests require a response.completed stream event."

                let! turn = decode model "" event

                return
                    { state with
                        terminal = Some(turn, continuation event) },
                    []
            else
                do! Failures.check event
                let! kind = Json.text "type" event

                match kind with
                | "response.output_text.delta"
                | "response.refusal.delta" ->
                    let! delta = Json.text "delta" event
                    return state, [ { reasoning = false; text = delta } ]
                | "response.reasoning_summary_text.delta"
                | "response.reasoning_text.delta" when
                    kind = "response.reasoning_summary_text.delta" || isDeepSeek model
                    ->
                    let! delta = Json.text "delta" event

                    return
                        { state with
                            summary = delta :: state.summary },
                        [ { reasoning = true; text = delta } ]
                | "response.output_item.done" ->
                    let! index = Json.int32 "output_index" event
                    let! item = Json.required "item" event

                    do!
                        Json.check
                            (index >= 0 && not (state.completed.ContainsKey index))
                            "Invalid or repeated response output index."

                    return
                        { state with
                            completed = state.completed.Add(index, item.Clone()) },
                        []
                | "response.completed"
                | "response.incomplete" ->
                    let! response = Json.obj "response" event
                    do! subscriptionTerminal model kind response
                    let! root = assemble state kind response
                    let! turn = decode model (state.summary |> List.rev |> String.concat "") root

                    let next =
                        if kind = "response.completed" then
                            continuation root
                        else
                            None

                    return
                        { state with
                            terminal = Some(turn, next) },
                        []
                | "response.failed"
                | "error" -> return! Error(Fault.malformed "Provider returned a failed response.")
                | _ -> return state, []
        }

    let finish state =
        state.terminal
        |> Option.map (fst >> Ok)
        |> Option.defaultValue (Error(Fault.malformed "Stream ended without a terminal response."))

    let completedContinuation state = state.terminal |> Option.bind snd
