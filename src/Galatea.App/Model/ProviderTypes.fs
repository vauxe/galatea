namespace Galatea.App

open System
open System.Text.Json
open System.Text.Json.Nodes
open Galatea.Core
open Galatea.Runtime

[<RequireQualifiedAccess>]
type ProviderKind =
    | Stub
    | Responses
    | Chat
    | Anthropic
    | ChatGpt
    | ChatGptLite

[<RequireQualifiedAccess>]
type ReasoningReplay =
    | None
    | SameModel
    | Always

type ProviderCapabilities =
    { parallelTools: bool
      strictSchema: bool
      reasoningReplay: ReasoningReplay
      reasoningField: string option
      reasoningSummary: string option }

module internal ProviderKind =
    let name =
        function
        | ProviderKind.Stub -> "stub"
        | ProviderKind.Responses -> "openai-responses"
        | ProviderKind.Chat -> "openai-chat"
        | ProviderKind.Anthropic -> "anthropic"
        | ProviderKind.ChatGpt -> "openai-chatgpt"
        | ProviderKind.ChatGptLite -> "openai-chatgpt-lite"

    let parse value =
        [ ProviderKind.Stub
          ProviderKind.Responses
          ProviderKind.Chat
          ProviderKind.Anthropic
          ProviderKind.ChatGpt
          ProviderKind.ChatGptLite ]
        |> List.tryFind (fun kind -> name kind = value)
        |> function
            | Some kind -> Ok kind
            | None -> Error "Unknown model dialect."

    let isCodex =
        function
        | ProviderKind.ChatGpt
        | ProviderKind.ChatGptLite -> true
        | ProviderKind.Stub
        | ProviderKind.Responses
        | ProviderKind.Chat
        | ProviderKind.Anthropic -> false

    let dialect =
        function
        | ProviderKind.Stub -> "stub"
        | ProviderKind.Responses
        | ProviderKind.ChatGpt
        | ProviderKind.ChatGptLite -> "responses"
        | ProviderKind.Anthropic -> "messages"
        | ProviderKind.Chat -> "chat"

    let defaultBaseUrl =
        function
        | ProviderKind.ChatGpt
        | ProviderKind.ChatGptLite -> "https://chatgpt.com/backend-api/codex"
        | ProviderKind.Anthropic -> "https://api.anthropic.com/v1"
        | ProviderKind.Stub
        | ProviderKind.Responses
        | ProviderKind.Chat -> "https://api.openai.com/v1"

    let defaultCapabilities kind =
        let chat = kind = ProviderKind.Chat
        let reasoning = not chat && kind <> ProviderKind.Stub

        { parallelTools = not chat
          strictSchema = not chat
          reasoningReplay =
            if reasoning then
                ReasoningReplay.SameModel
            else
                ReasoningReplay.None
          reasoningField = None
          reasoningSummary = if reasoning then Some "summary" else None }

type ProviderConfiguration =
    { kind: ProviderKind
      model: string
      baseUrl: string
      keyEnvironment: string option
      authFile: string option
      maxOutputTokens: int64
      contextWindow: int64
      reasoningEffort: string option
      capabilities: ProviderCapabilities
      maxResponseBytes: int
      maxEnvelopeBytes: int }

module internal ProviderJson =
    exception InvalidResponse of string
    exception InvalidRequest of string

    let require =
        function
        | Ok value -> value
        | Error error -> raise (InvalidResponse(sprintf "%A" error))

    let node (fields: (string * (JsonNode | null)) list) =
        let value = JsonObject()

        for key, content in fields do
            value[key] <- content

        value

    let text value : JsonNode =
        (JsonValue.Create(value: string) |> nonNull) :> JsonNode

    let number value : JsonNode = JsonValue.Create(value: int64)
    let boolean value : JsonNode = JsonValue.Create(value: bool)

    let array (values: seq<JsonNode | null>) =
        let array = JsonArray()

        for value in values do
            array.Add value

        array

    let asObject (value: JsonElement) =
        if value.ValueKind <> JsonValueKind.Object then
            raise (InvalidResponse "Expected a JSON object.")

        value

    let field value name =
        match (asObject value).TryGetProperty(name: string) with
        | true, found -> Some found
        | _ -> None

    let requiredField value name =
        field value name
        |> Option.defaultWith (fun () -> raise (InvalidResponse("Missing " + name)))

    let optionalObject value name =
        field value name
        |> Option.bind (fun value ->
            if value.ValueKind = JsonValueKind.Null then
                None
            else
                Some(asObject value))

    let objectNode value =
        (JsonNode.Parse((asObject value).GetRawText()) |> nonNull).AsObject()

    let asInt32 (value: JsonElement) =
        if value.ValueKind <> JsonValueKind.Number then
            raise (InvalidResponse "Expected a 32-bit JSON integer.")

        match value.TryGetInt32() with
        | true, value -> value
        | false, _ -> raise (InvalidResponse "Expected a 32-bit JSON integer.")

    let asString (value: JsonElement) =
        if value.ValueKind <> JsonValueKind.String then
            raise (InvalidResponse "Expected a JSON string.")

        value.GetString()
        |> Option.ofObj
        |> Option.defaultWith (fun () -> raise (InvalidResponse "Missing string."))

    let stringField value name = requiredField value name |> asString

    let optionalString value name =
        field value name
        |> Option.bind (fun value ->
            if value.ValueKind = JsonValueKind.Null then
                None
            else
                Some(asString value))

    let items (value: JsonElement) =
        if value.ValueKind <> JsonValueKind.Array then
            raise (InvalidResponse "Expected a JSON array.")

        value.EnumerateArray() |> Seq.toList

    let count value name =
        field value name
        |> Option.bind (fun value ->
            if value.ValueKind <> JsonValueKind.Number then
                None
            else
                match value.TryGetInt64() with
                | true, count when count >= 0L -> Some count
                | _ -> None)

    let parse value =
        MachineJson.parseObject "Provider JSON" value |> require

    let content limits value = Content.text limits value |> require

    let visibleReasoning values =
        let value = String.concat "" values
        let count = min 65_536 value.Length

        let count =
            if count > 0 && Char.IsHighSurrogate value[count - 1] then
                count - 1
            else
                count

        if count = 0 then None else Some(value.Substring(0, count))

    let sourceHeader (source: InputSource) =
        let attribution =
            JsonSerializer.Serialize
                {| principal = source.principal
                   channel = source.channel
                   origin = sprintf "%A" source.origin |}

        "Source: " + attribution

    let sourceText source body =
        sourceHeader source + "\n" + Content.preview body

    // Strict mode may only constrain generation when it preserves the declared contract.
    // In particular, do not invent null semantics for optional fields on external tools.
    let rec supportsStrict (schema: JsonNode | null) =
        match schema with
        | :? JsonObject as value ->
            let nested (keyword: string) =
                match value[keyword] with
                | :? JsonArray as values -> values |> Seq.forall supportsStrict
                | null -> true
                | _ -> false

            let objects =
                match value["properties"] with
                | :? JsonObject as properties ->
                    let required =
                        match value["required"] with
                        | :? JsonArray as values ->
                            values |> Seq.map (fun item -> (nonNull item).GetValue<string>()) |> Set.ofSeq
                        | _ -> Set.empty

                    let closed =
                        match value["additionalProperties"] with
                        | :? JsonValue as flag -> flag.ToJsonString() = "false"
                        | _ -> false

                    closed
                    && required = (properties |> Seq.map _.Key |> Set.ofSeq)
                    && properties |> Seq.forall (fun property -> supportsStrict property.Value)
                | _ ->
                    match value["type"] with
                    | :? JsonValue as kind when kind.ToJsonString() = "\"object\"" -> false
                    | _ -> true

            objects
            && nested "anyOf"
            && isNull value["oneOf"]
            && isNull value["allOf"]
            && isNull value["$ref"]
            && (match value["items"] with
                | null -> true
                | item -> supportsStrict item)
        | _ -> false

    let dialect configuration = ProviderKind.dialect configuration.kind

    let withEnvelope
        limits
        (configuration: ProviderConfiguration)
        (request: TurnRequest)
        content
        (response: TurnResponse)
        =
        let admitted = Admission.items limits request.tools response |> Transcript.response

        // Removed items invalidate native positions. Keep their existing diagnostics.
        if admitted.Length <> response.items.Length then
            response
        else
            match ExactText.tryCreate (int64 configuration.maxEnvelopeBytes) content with
            | Ok content ->
                { response with
                    envelope =
                        Some
                            { startIndex = request.conversation.Length
                              itemCount = admitted.Length
                              outputTokens = response.usage.outputTokens
                              dialect = dialect configuration
                              model = configuration.model
                              prefixDigest = request.prefixDigest
                              predecessorsRemoved = false
                              content = content } }
            | Error _ ->
                { response with
                    items =
                        response.items
                        @ [ ModelItem.Invalid
                                "Provider continuity exceeds max_model_envelope_bytes; native replay data was not retained." ] }

    let reusable (configuration: ProviderConfiguration) (request: TurnRequest) (envelope: NativeEnvelope) =
        envelope.dialect = dialect configuration
        && envelope.prefixDigest = request.prefixDigest
        && not envelope.predecessorsRemoved
        && envelope.startIndex <= request.conversation.Length
        && (match configuration.capabilities.reasoningReplay with
            | ReasoningReplay.None -> false
            | ReasoningReplay.SameModel -> envelope.model = configuration.model
            | ReasoningReplay.Always -> true)
