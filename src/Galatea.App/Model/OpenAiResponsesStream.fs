namespace Galatea.App

open System
open System.IO
open System.Net
open System.Net.WebSockets
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime
open Galatea.App.ProviderProtocol

module OpenAiResponsesStream =

    open ProviderJson
    open ProviderHttp
    open OpenAiResponsesCodec

    // Stream state is controlled by provider events, so deliberate state rejection is a failed provider response.
    let private invalidOp message = ProviderFailure.invalidResponse message

    type internal ResponsesTerminal =
        { termination: ModelTermination
          outputJson: string
          usage: ModelUsage option }

    let internal responseData (root: JsonElement) =
        match tryProperty root "response" with
        | Some response when response.ValueKind = JsonValueKind.Object ->
            match tryProperty response "id" with
            | Some id ->
                let responseId =
                    JsonValue.tryString id
                    |> Option.filter (System.String.IsNullOrWhiteSpace >> not)
                    |> Option.defaultWith (fun () -> invalidOp "Responses event was missing response id")

                response, responseId
            | _ -> invalidOp "Responses event was missing response id"
        | _ -> invalidOp "Responses event was missing response"

    let internal responseUsage (response: JsonElement) =
        match tryProperty response "usage" with
        | Some usage when usage.ValueKind = JsonValueKind.Object ->
            let cache =
                match tryProperty usage "input_tokens_details" with
                | None -> Some(0L, 0L)
                | Some details when details.ValueKind = JsonValueKind.Null -> Some(0L, 0L)
                | Some details when details.ValueKind = JsonValueKind.Object ->
                    match
                        tryOptionalTokenCount details "cached_tokens",
                        tryOptionalTokenCount details "cache_write_tokens"
                    with
                    | Some read, Some write -> Some(read, write)
                    | _ -> None
                | Some _ -> None

            match tryTokenCount usage "input_tokens", tryTokenCount usage "output_tokens", cache with
            | Some input, Some output, Some(cacheRead, cacheWrite) ->
                Some
                    { totalInputTokens = input
                      outputTokens = output
                      cacheReadTokens = cacheRead
                      cacheWriteTokens = cacheWrite }
            | _ -> None
        | Some usage when usage.ValueKind = JsonValueKind.Null -> None
        | None -> None
        | Some _ -> None

    let internal streamErrorMessage (root: JsonElement) =
        let stringAt (path: string list) =
            (Some root, path)
            ||> List.fold (fun element field -> element |> Option.bind (fun value -> tryProperty value field))
            |> Option.bind JsonValue.tryString

        [ [ "message" ]; [ "error"; "message" ]; [ "response"; "error"; "message" ] ]
        |> List.tryPick stringAt
        |> Option.defaultValue (stringPropertyOr root "type" "stream failed")

    let internal wrappedErrorStatus (root: JsonElement) =
        [ "status"; "status_code" ]
        |> List.tryPick (fun field ->
            match tryProperty root field with
            | Some value when value.ValueKind = JsonValueKind.Number ->
                match value.TryGetInt32() with
                | true, status when status >= 100 && status <= 599 -> Some(enum<HttpStatusCode> status)
                | _ -> None
            | _ -> None)

    let internal validateTerminalStatuses (termination: ModelTermination) (output: JsonElement) =
        for item in output.EnumerateArray() do
            let status =
                match stringPropertyOr item "type" "" with
                | "message" -> outputStatus true "message" item
                | "function_call" -> outputStatus false "function_call" item
                | "reasoning" -> outputStatus false "reasoning" item
                | _ -> None

            match termination, status with
            | ModelTermination.Complete, Some "completed"
            | ModelTermination.Complete, None
            | ModelTermination.OutputLimit, Some "completed"
            | ModelTermination.OutputLimit, Some "incomplete"
            | ModelTermination.OutputLimit, None -> ()
            | _ -> invalidOp "terminal output item status contradicted the response termination"

    let responsesStreamReply
        (maxResponseBytes: int)
        (url: string)
        (authorize: RequestAuthorizer)
        (body: string)
        (compress: bool)
        (ct: System.Threading.CancellationToken)
        : Task<ModelResponse> =
        task {
            let mutable responseId: string option = None
            let mutable terminal: ResponsesTerminal option = None

            let startResponse root =
                let _, id = responseData root

                match responseId with
                | None -> responseId <- Some id
                | Some _ -> invalidOp "Responses stream started more than one response"

            let terminalResponse termination expectedStatus root =
                let response, id = responseData root

                match responseId with
                | None -> invalidOp "Responses terminal event occurred before response.created"
                | Some current when current <> id -> invalidOp "Responses stream mixed response ids"
                | Some _ -> ()

                match tryProperty response "status" with
                | Some value when JsonValue.tryString value = Some expectedStatus -> ()
                | _ -> invalidOp "terminal response status contradicted its event type"

                let absentOrNull field =
                    match tryProperty response field with
                    | None -> true
                    | Some value -> value.ValueKind = JsonValueKind.Null

                if
                    not (absentOrNull "error")
                    || (termination = ModelTermination.Complete
                        && not (absentOrNull "incomplete_details"))
                then
                    invalidOp "terminal response carried contradictory error or incomplete details"

                let output =
                    match tryProperty response "output" with
                    | Some value when value.ValueKind = JsonValueKind.Array -> value
                    | _ -> invalidOp "terminal response was missing output"

                outputParts (output.EnumerateArray()) |> ignore
                validateTerminalStatuses termination output

                terminal <-
                    Some
                        { termination = termination
                          outputJson = output.GetRawText()
                          usage = responseUsage response }

            let incompleteReason (root: JsonElement) =
                tryProperty root "response"
                |> Option.bind (fun response -> tryProperty response "incomplete_details")
                |> Option.bind (fun details -> tryProperty details "reason")
                |> Option.bind JsonValue.tryString

            let onData (payload: string) =
                use document = JsonDocument.Parse payload
                let root = document.RootElement
                let eventType = stringPropertyOr root "type" ""

                match eventType with
                | "response.created" -> startResponse root
                | "response.completed" -> terminalResponse ModelTermination.Complete "completed" root
                | "response.incomplete" ->
                    match incompleteReason root with
                    | Some "max_output_tokens" -> terminalResponse ModelTermination.OutputLimit "incomplete" root
                    | Some reason -> invalidOp ("Responses stream incomplete: " + reason)
                    | None -> invalidOp "Responses stream incomplete without a usable reason"
                | "response.failed"
                | "error" -> invalidOp (streamErrorMessage root)
                | _ when responseId.IsNone -> invalidOp "Responses event occurred before response.created"
                | _ -> ()

            do!
                readSse
                    maxResponseBytes
                    url
                    authorize
                    body
                    compress
                    (fun payload ->
                        onData payload
                        terminal.IsNone)
                    ct

            match terminal with
            | None -> return invalidOp "Responses stream ended before a terminal response event"
            | Some completed ->
                let response =
                    extractResponses (sprintf "{\"output\":%s}" completed.outputJson)
                    |> ModelResponse.withTermination completed.termination

                return
                    completed.usage
                    |> Option.map (fun usage -> ModelResponse.withUsage usage response)
                    |> Option.defaultValue response
        }

    type internal CodexReply =
        { response: ModelResponse
          responseId: string
          outputItems: string list }

    type internal CodexStreamError(status: HttpStatusCode option, message: string) =
        inherit InvalidOperationException(message)
        member _.Status = status

    let rec internal jsonHeaderValue (value: JsonElement) =
        match value.ValueKind with
        | JsonValueKind.String -> value.GetString() |> Option.ofObj
        | JsonValueKind.Array -> value.EnumerateArray() |> Seq.tryHead |> Option.bind jsonHeaderValue
        | _ -> None

    let internal tryJsonHeader (name: string) (headers: JsonElement) =
        if headers.ValueKind <> JsonValueKind.Object then
            None
        else
            headers.EnumerateObject()
            |> Seq.tryPick (fun header ->
                if Ascii.EqualsIgnoreCase(header.Name.AsSpan(), name.AsSpan()) then
                    jsonHeaderValue header.Value
                else
                    None)

    type internal CodexReplyAccumulator(onTurnState: string -> unit) =
        let mutable responseId: string option = None
        let completedItems = System.Collections.Generic.List<string>()
        let mutable terminalId: string option = None
        let mutable usage: ModelUsage option = None

        member _.IsComplete = terminalId.IsSome

        member _.Accept(payload: string) =
            use document = JsonDocument.Parse payload
            let root = document.RootElement

            match stringPropertyOr root "type" "" with
            | "response.metadata" ->
                (tryProperty root "headers" |> Option.bind (tryJsonHeader codexTurnStateHeader))
                |> Option.iter onTurnState
            | "response.created" ->
                let _, id = responseData root

                match responseId with
                | None -> responseId <- Some id
                | Some _ -> invalidOp "Codex Responses stream started more than one response"
            | "response.output_item.done" ->
                match tryProperty root "item" with
                | Some item when item.ValueKind = JsonValueKind.Object ->
                    codexOutputParts [ item ] |> ignore
                    completedItems.Add(item.GetRawText())
                | _ -> invalidOp "Codex Responses completed output item was malformed"
            | "response.completed" ->
                let response, id = responseData root

                match responseId with
                | Some current when current <> id -> invalidOp "Codex Responses stream mixed response ids"
                | _ -> ()

                match tryProperty response "end_turn" with
                | None -> ()
                | Some value when value.ValueKind = JsonValueKind.Null || value.ValueKind = JsonValueKind.True -> ()
                | Some value when value.ValueKind = JsonValueKind.False ->
                    invalidOp "Codex Responses requested an unsupported follow-up turn"
                | Some _ -> invalidOp "Codex Responses end_turn was malformed"

                usage <- responseUsage response
                terminalId <- Some id
            | "response.incomplete" -> invalidOp "Codex Responses stream was incomplete"
            | "response.failed" -> invalidOp (streamErrorMessage root)
            | "error" -> raise (CodexStreamError(wrappedErrorStatus root, streamErrorMessage root))
            | _ -> ()

        member _.Finish() =
            match terminalId with
            | None -> invalidOp "Codex Responses stream ended before response.completed"
            | Some id ->
                let outputItems = List.ofSeq completedItems
                let outputJson = outputItems |> String.concat "," |> sprintf "[%s]"

                let response = extractWith codexOutputParts (sprintf "{\"output\":%s}" outputJson)

                { response =
                    usage
                    |> Option.map (fun observed -> ModelResponse.withUsage observed response)
                    |> Option.defaultValue response
                  responseId = id
                  outputItems = outputItems }
