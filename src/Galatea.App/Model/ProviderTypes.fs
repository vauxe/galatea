namespace Galatea.App

open System
open System.Text.Json
open System.Text.Json.Nodes
open Galatea.Core
open Galatea.Runtime

type ProviderKind = Galatea.Protocol.ProviderKind

[<RequireQualifiedAccess>]
type ReasoningReplay =
    | None
    | SameModel
    | Always

[<RequireQualifiedAccess>]
type ReasoningSummary =
    | Disabled
    | Auto
    | Concise
    | Detailed
    | Summarized
    | ChatField of string

    member this.chatField =
        match this with
        | ReasoningSummary.ChatField name -> Some name
        | _ -> None

    member this.responseValue =
        match this with
        | ReasoningSummary.Auto -> Some "auto"
        | ReasoningSummary.Concise -> Some "concise"
        | ReasoningSummary.Detailed -> Some "detailed"
        | _ -> None

type ProviderCapabilities =
    { imageInput: bool option
      imageDetailOriginal: bool option
      unifiedImageBudget: bool
      websockets: bool
      adaptiveThinking: bool
      parallelTools: bool
      strictSchema: bool
      reasoningReplay: ReasoningReplay
      reasoningField: string option
      reasoningSummary: ReasoningSummary }

[<RequireQualifiedAccess>]
type ProviderDialect =
    | Stub
    | Responses
    | Chat
    | Messages

    /// The stored and wire name, used by native envelopes and Session bindings.
    member this.key =
        match this with
        | Stub -> "stub"
        | Responses -> "responses"
        | Chat -> "chat"
        | Messages -> "messages"

module internal ProviderKind =
    let name (kind: ProviderKind) = kind.key

    let isSubscription =
        function
        | ProviderKind.ChatGpt -> true
        | ProviderKind.Stub
        | ProviderKind.Responses
        | ProviderKind.Chat
        | ProviderKind.Anthropic
        | ProviderKind.DeepSeekChat
        | ProviderKind.DeepSeekResponses -> false

    let dialect =
        function
        | ProviderKind.Stub -> ProviderDialect.Stub
        | ProviderKind.Responses
        | ProviderKind.ChatGpt
        | ProviderKind.DeepSeekResponses -> ProviderDialect.Responses
        | ProviderKind.Anthropic -> ProviderDialect.Messages
        | ProviderKind.Chat
        | ProviderKind.DeepSeekChat -> ProviderDialect.Chat

    let isDeepSeek kind =
        kind = ProviderKind.DeepSeekChat || kind = ProviderKind.DeepSeekResponses

    let defaultBaseUrl =
        function
        | ProviderKind.Anthropic -> "https://api.anthropic.com/v1"
        | ProviderKind.DeepSeekChat
        | ProviderKind.DeepSeekResponses -> "https://api.deepseek.com"
        | ProviderKind.Stub
        | ProviderKind.Responses
        | ProviderKind.ChatGpt
        | ProviderKind.Chat -> "https://api.openai.com/v1"

    let defaultCapabilities kind =
        let chat = kind = ProviderKind.Chat
        let reasoning = not chat && kind <> ProviderKind.Stub

        { imageInput = None
          imageDetailOriginal = None
          unifiedImageBudget = true
          websockets = kind = ProviderKind.Responses
          adaptiveThinking = false
          parallelTools = not chat
          strictSchema = not chat && not (isDeepSeek kind)
          reasoningReplay =
            if reasoning then
                ReasoningReplay.SameModel
            else
                ReasoningReplay.None
          reasoningField =
            if kind = ProviderKind.DeepSeekChat then
                Some "reasoning_content"
            else
                None
          reasoningSummary =
            match kind with
            | ProviderKind.Responses
            | ProviderKind.ChatGpt -> ReasoningSummary.Auto
            | ProviderKind.Anthropic -> ReasoningSummary.Summarized
            | ProviderKind.DeepSeekChat -> ReasoningSummary.ChatField "reasoning_content"
            | _ -> ReasoningSummary.Disabled }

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
    let require (result: Result<'value, string>) =
        result |> Result.defaultWith (JsonValue.InvalidJson >> raise)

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

    let objectNode value =
        (JsonSerializer.SerializeToNode(JsonValue.asObject value) |> nonNull).AsObject()

    let count value name =
        JsonValue.field value name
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

    let sourceText source body =
        InputSource.header source + "\n" + Content.preview body

    let private strictKeywords =
        set
            [ "type"
              "properties"
              "required"
              "additionalProperties"
              "items"
              "anyOf"
              "enum"
              "const"
              "title"
              "description"
              "format"
              "minItems" ]

    let private strictOpenAiKeywords =
        set
            [ "pattern"
              "minimum"
              "maximum"
              "exclusiveMinimum"
              "exclusiveMaximum"
              "multipleOf"
              "maxItems" ]

    // Strict mode may only constrain generation when it preserves the declared contract.
    // In particular, do not invent null semantics for optional fields on external tools.
    let rec private strictNode dialect (schema: JsonNode | null) =
        match schema with
        | :? JsonObject as value ->
            let nested (keyword: string) =
                match value[keyword] with
                | :? JsonArray as values -> values |> Seq.forall (strictNode dialect)
                | null -> true
                | _ -> false

            let objects =
                match value["properties"] with
                | :? JsonObject as properties ->
                    let required =
                        match value["required"] with
                        | :? JsonArray as values ->
                            values
                            |> Seq.map (fun item -> if isNull item then "" else (nonNull item).ToJsonString())
                            |> Set.ofSeq
                        | _ -> Set.empty

                    let closed =
                        match value["additionalProperties"] with
                        | :? JsonValue as flag -> flag.ToJsonString() = "false"
                        | _ -> false

                    let names =
                        properties
                        |> Seq.map (fun property -> JsonSerializer.Serialize property.Key)
                        |> Set.ofSeq

                    closed
                    && (isNull value["required"] || value["required"] :? JsonArray)
                    && (if dialect = ProviderDialect.Messages then
                            Set.isSubset required names
                        else
                            required = names)
                    && properties |> Seq.forall (fun property -> strictNode dialect property.Value)
                | _ ->
                    match value["type"] with
                    | :? JsonValue as kind when kind.ToJsonString() = "\"object\"" -> false
                    | :? JsonArray as kinds when
                        kinds
                        |> Seq.exists (fun kind -> not (isNull kind) && (nonNull kind).ToJsonString() = "\"object\"")
                        ->
                        false
                    | _ -> true

            objects
            && nested "anyOf"
            && value
               |> Seq.forall (fun property ->
                   Set.contains property.Key strictKeywords
                   || (dialect <> ProviderDialect.Messages
                       && Set.contains property.Key strictOpenAiKeywords))
            && (match value["enum"] with
                | null -> true
                | :? JsonArray as values -> values |> Seq.forall (fun item -> isNull item || item :? JsonValue)
                | _ -> false)
            && (isNull value["const"] || value["const"] :? JsonValue)
            && (match value["format"] with
                | null -> true
                | :? JsonValue as format ->
                    [ "date-time"
                      "time"
                      "date"
                      "duration"
                      "email"
                      "hostname"
                      "ipv4"
                      "ipv6"
                      "uuid"
                      if dialect = ProviderDialect.Messages then
                          "uri" ]
                    |> List.exists (fun supported -> format.ToJsonString() = JsonSerializer.Serialize supported)
                | _ -> false)
            && (dialect <> ProviderDialect.Messages
                || (match value["minItems"] with
                    | null -> true
                    | value -> value.ToJsonString() = "0" || value.ToJsonString() = "1"))
            && (match value["items"] with
                | null -> true
                | item -> strictNode dialect item)
        | _ -> false

    // OpenAI applies aggregate limits in addition to the supported schema subset.
    let private withinOpenAiLimits schema =
        let mutable properties = 0
        let mutable enumValues = 0
        let mutable characters = 0
        let mutable allowed = true

        let stringLength (value: JsonNode | null) =
            match value with
            | :? JsonValue as value ->
                match value.TryGetValue<string>() with
                | true, text -> (nonNull text).Length
                | _ -> 0
            | _ -> 0

        let rec visit depth (schema: JsonNode | null) =
            match schema with
            | :? JsonObject as value ->
                let objectDepth =
                    match value["properties"] with
                    | :? JsonObject -> depth + 1
                    | _ -> depth

                allowed <- allowed && objectDepth <= 10

                match value["properties"] with
                | :? JsonObject as fields ->
                    properties <- properties + fields.Count

                    for field in fields do
                        characters <- characters + field.Key.Length
                        visit objectDepth field.Value
                | _ -> ()

                match value["enum"] with
                | :? JsonArray as values ->
                    let length = values |> Seq.sumBy stringLength
                    enumValues <- enumValues + values.Count
                    characters <- characters + length
                    allowed <- allowed && (values.Count <= 250 || length <= 15000)
                | _ -> ()

                characters <- characters + stringLength value["const"]
                visit objectDepth value["items"]

                match value["anyOf"] with
                | :? JsonArray as choices -> choices |> Seq.iter (visit objectDepth)
                | _ -> ()
            | _ -> ()

        visit 0 schema
        allowed && properties <= 5000 && enumValues <= 1000 && characters <= 120000

    let supportsStrict dialect (schema: JsonNode | null) =
        match schema with
        | :? JsonObject as root ->
            not (isNull root["type"])
            && (nonNull root["type"]).ToJsonString() = "\"object\""
            && isNull root["anyOf"]
            && strictNode dialect root
            && (dialect = ProviderDialect.Messages || withinOpenAiLimits root)
        | _ -> false

    let dialect configuration =
        (ProviderKind.dialect configuration.kind).key

    let digest (value: string) =
        value |> Utf8.encode |> ContentDigest.compute |> ContentDigest.toText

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
                                "Provider continuity exceeds the retained envelope limit; native replay data was not retained." ] }

    let reusable (configuration: ProviderConfiguration) (request: TurnRequest) =
        let length = request.conversation.Length

        fun (envelope: NativeEnvelope) ->
            envelope.dialect = dialect configuration
            && envelope.prefixDigest = request.prefixDigest
            && not envelope.predecessorsRemoved
            && envelope.startIndex <= length
            && (match configuration.capabilities.reasoningReplay with
                | ReasoningReplay.None -> false
                | ReasoningReplay.SameModel -> envelope.model = configuration.model
                | ReasoningReplay.Always -> true)

    // A client-tool loop can span several assistant messages. Its reasoning is
    // protocol state until an assistant message without tool calls ends the loop.
    let reasoningReplay configuration (request: TurnRequest) =
        let assistant =
            function
            | TranscriptItem.AssistantText _
            | TranscriptItem.ToolCall _ -> true
            | _ -> false

        let rec toolLoop remaining indices =
            let remaining = remaining |> List.skipWhile (snd >> assistant >> not)
            let group = remaining |> List.takeWhile (snd >> assistant)

            if
                group
                |> List.exists (function
                    | _, TranscriptItem.ToolCall _ -> true
                    | _ -> false)
            then
                toolLoop (List.skip group.Length remaining) (Set.union indices (group |> List.map fst |> Set.ofList))
            else
                indices

        let required = toolLoop (request.conversation |> List.indexed |> List.rev) Set.empty
        let length = request.conversation.Length
        let optional = reusable configuration request

        fun (envelope: NativeEnvelope) ->
            // DeepSeek plaintext thinking is required across completed turns when
            // tools are present. It is not bound to an immutable signed prefix.
            (ProviderKind.isDeepSeek configuration.kind
             && not request.tools.IsEmpty
             && envelope.dialect = dialect configuration
             && envelope.model = configuration.model
             && envelope.startIndex <= length)
            || optional envelope
            || (envelope.dialect = dialect configuration
                && envelope.model = configuration.model
                && Set.contains envelope.startIndex required)
