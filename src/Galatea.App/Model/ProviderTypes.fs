namespace Galatea.App

open System
open System.Text.Json
open System.Text.Json.Nodes
open Galatea.Core
open Galatea.Json
open Galatea.Runtime

type ProviderKind = Galatea.Protocol.ProviderKind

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
    let isSubscription kind = kind = ProviderKind.ChatGpt

    let isDeepSeek kind =
        kind = ProviderKind.DeepSeekChat || kind = ProviderKind.DeepSeekResponses

    let dialect =
        function
        | ProviderKind.Stub -> ProviderDialect.Stub
        | ProviderKind.Responses
        | ProviderKind.ChatGpt
        | ProviderKind.DeepSeekResponses -> ProviderDialect.Responses
        | ProviderKind.Anthropic -> ProviderDialect.Messages
        | ProviderKind.Chat
        | ProviderKind.DeepSeekChat -> ProviderDialect.Chat

    let defaultBaseUrl =
        function
        | ProviderKind.Anthropic -> "https://api.anthropic.com/v1"
        | ProviderKind.DeepSeekChat
        | ProviderKind.DeepSeekResponses -> "https://api.deepseek.com"
        | ProviderKind.Stub
        | ProviderKind.Responses
        | ProviderKind.ChatGpt
        | ProviderKind.Chat -> "https://api.openai.com/v1"

type ProviderConfiguration =
    { kind: ProviderKind
      model: string
      baseUrl: string
      keyEnvironment: string option
      authFile: string option
      maxOutputTokens: int64
      contextWindow: int64
      reasoningEffort: string option
      maxResponseBytes: int
      maxEnvelopeBytes: int }

module internal ProviderJson =
    /// Raised by the strict provider JSON readers below. Each message names what was expected.
    exception InvalidJson of string

    let asObject (value: JsonElement) =
        if value.ValueKind <> JsonValueKind.Object then
            raise (InvalidJson "Expected a JSON object.")

        value

    let field value name =
        match (asObject value).TryGetProperty(name: string) with
        | true, found -> Some found
        | _ -> None

    let requiredField value name =
        field value name
        |> Option.defaultWith (fun () -> raise (InvalidJson("Missing " + name)))

    let optionalObject value name =
        field value name
        |> Option.bind (fun value ->
            if value.ValueKind = JsonValueKind.Null then
                None
            else
                Some(asObject value))

    let asInt32 (value: JsonElement) =
        let mutable number = 0

        if value.ValueKind <> JsonValueKind.Number || not (value.TryGetInt32(&number)) then
            raise (InvalidJson "Expected a 32-bit JSON integer.")

        number

    let asString (value: JsonElement) =
        StrictJson.text value
        |> Option.defaultWith (fun () -> raise (InvalidJson "Expected a JSON string."))

    let stringField value name =
        match requiredField value name |> StrictJson.text with
        | Some text -> text
        | None -> raise (InvalidJson(name + " must be a JSON string."))

    let optionalString value name =
        field value name
        |> Option.bind (fun value ->
            if value.ValueKind = JsonValueKind.Null then
                None
            else
                Some(asString value))

    let items (value: JsonElement) =
        if value.ValueKind <> JsonValueKind.Array then
            raise (InvalidJson "Expected a JSON array.")

        value.EnumerateArray() |> Seq.toList

    let require (result: Result<'value, string>) =
        result |> Result.defaultWith (InvalidJson >> raise)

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
        (JsonSerializer.SerializeToNode(asObject value) |> nonNull).AsObject()

    let count value name =
        match field value name with
        | Some field when field.ValueKind = JsonValueKind.Number ->
            match field.TryGetInt64() with
            | true, count when count >= 0L -> Some count
            | _ -> None
        | _ -> None

    let parse (value: string) =
        StrictJson.parseObject "Provider JSON" value |> require

    let content limits value = Content.text limits value |> require

    let invalidItem detail =
        ModelItem.Invalid(UnicodeText.prefixScalars 300 detail)

    let toolCall (limits: ContentLimits) id name arguments =
        parse arguments |> ignore

        ModelItem.ToolCall
            { providerCallId = id
              name = name
              arguments =
                ExactText.tryCreate limits.maxInlineUtf8Bytes arguments
                |> Result.mapError _.Message
                |> require }

    let emitDelta (context: OperationContext) reasoning value =
        context.stream
            { session = context.session
              turn = context.callId
              reasoning = reasoning
              text = value }

    let groupByIndex entries =
        let grouped =
            entries
            |> Seq.groupBy fst
            |> Seq.map (fun (index, items) -> index, items |> Seq.map snd |> Seq.toList)
            |> Map.ofSeq

        fun index -> Map.tryFind index grouped |> Option.defaultValue []

    let visibleReasoning values =
        let value = String.concat "" values
        let n = min 65_536 value.Length

        let n =
            if n > 0 && Char.IsHighSurrogate value[n - 1] then
                n - 1
            else
                n

        if n = 0 then None else Some(value.Substring(0, n))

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

    let private strictFormats =
        set
            [ "date-time"
              "time"
              "date"
              "duration"
              "email"
              "hostname"
              "ipv4"
              "ipv6"
              "uuid" ]

    let private tryString (node: JsonNode | null) =
        match node with
        | :? JsonValue as value ->
            match value.TryGetValue<string>() with
            | true, text -> Some(nonNull text)
            | _ -> None
        | _ -> None

    let private arrayForAll allowNull check (node: JsonNode | null) =
        match node with
        | null -> allowNull
        | :? JsonArray as values -> Seq.forall check values
        | _ -> false

    // Strict mode may only constrain generation when it preserves the declared contract.
    // In particular, do not invent null semantics for optional fields on external tools.
    let rec private strictNode dialect (schema: JsonNode | null) =
        match schema with
        | :? JsonObject as value ->
            let objects =
                match value["properties"] with
                | :? JsonObject as properties ->
                    let required =
                        match value["required"] with
                        | null -> Some Set.empty
                        | :? JsonArray as values ->
                            let names = values |> Seq.choose tryString |> Seq.toArray

                            if names.Length = values.Count then
                                Some(Set.ofArray names)
                            else
                                None
                        | _ -> None

                    let names = properties |> Seq.map _.Key |> Set.ofSeq

                    (match value["additionalProperties"] with
                     | :? JsonValue as flag -> flag.ToJsonString() = "false"
                     | _ -> false)
                    && (match required with
                        | Some req when dialect = ProviderDialect.Messages -> Set.isSubset req names
                        | Some req -> req = names
                        | None -> false)
                    && properties |> Seq.forall (fun property -> strictNode dialect property.Value)
                | _ ->
                    tryString value["type"] <> Some "object"
                    && match value["type"] with
                       | :? JsonArray as kinds -> kinds |> Seq.forall (fun kind -> tryString kind <> Some "object")
                       | _ -> true

            objects
            && arrayForAll true (strictNode dialect) value["anyOf"]
            && value
               |> Seq.forall (fun property ->
                   Set.contains property.Key strictKeywords
                   || (dialect <> ProviderDialect.Messages
                       && Set.contains property.Key strictOpenAiKeywords))
            && arrayForAll true (fun item -> isNull item || item :? JsonValue) value["enum"]
            && (isNull value["const"] || value["const"] :? JsonValue)
            && (isNull value["format"]
                || match tryString value["format"] with
                   | Some format ->
                       Set.contains format strictFormats
                       || (dialect = ProviderDialect.Messages && format = "uri")
                   | None -> false)
            && (dialect <> ProviderDialect.Messages
                || isNull value["minItems"]
                || (let raw = (nonNull value["minItems"]).ToJsonString() in raw = "0" || raw = "1"))
            && (isNull value["items"] || strictNode dialect value["items"])
        | _ -> false

    // OpenAI applies aggregate limits in addition to the supported schema subset.
    let private withinOpenAiLimits schema =
        let mutable properties = 0
        let mutable enumValues = 0
        let mutable characters = 0
        let mutable allowed = true

        let stringLength node =
            tryString node |> Option.map _.Length |> Option.defaultValue 0

        let rec visit depth (schema: JsonNode | null) =
            match schema with
            | :? JsonObject as value ->
                let objectDepth =
                    match value["properties"] with
                    | :? JsonObject as fields ->
                        properties <- properties + fields.Count

                        for field in fields do
                            characters <- characters + field.Key.Length
                            visit (depth + 1) field.Value

                        depth + 1
                    | _ -> depth

                allowed <- allowed && objectDepth <= 10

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
            tryString root["type"] = Some "object"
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

    let hasIntactPrefix prefixDigest (envelope: NativeEnvelope) =
        envelope.prefixDigest = prefixDigest && not envelope.predecessorsRemoved

    let matchesNativeEnvelope configuration length =
        let key = dialect configuration

        fun (envelope: NativeEnvelope) ->
            envelope.dialect = key
            && envelope.model = configuration.model
            && envelope.startIndex <= length

    // A client-tool loop ends at an assistant message without tool calls.
    let private toolLoopIndices conversation =
        let assistant =
            function
            | TranscriptItem.AssistantText _
            | TranscriptItem.ToolCall _ -> true
            | _ -> false

        let rec collect remaining indices =
            let remaining = List.skipWhile (snd >> assistant >> not) remaining
            let group = List.takeWhile (snd >> assistant) remaining

            if
                group
                |> List.exists (function
                    | _, TranscriptItem.ToolCall _ -> true
                    | _ -> false)
            then
                collect
                    (List.skip group.Length remaining)
                    (List.fold (fun found (index, _) -> Set.add index found) indices group)
            else
                indices

        collect (conversation |> List.indexed |> List.rev) Set.empty

    let reasoningReplay configuration (request: TurnRequest) coveredItems =
        let matches =
            coveredItems
            |> Option.defaultWith (fun () -> request.conversation.Length)
            |> matchesNativeEnvelope configuration

        let required =
            lazy
                (let conversation =
                    match coveredItems with
                    | Some count -> List.take count request.conversation
                    | None -> request.conversation

                 toolLoopIndices conversation)

        let keepsReasoning =
            ProviderKind.isDeepSeek configuration.kind && not request.tools.IsEmpty

        fun envelope ->
            matches envelope
            && (keepsReasoning
                || hasIntactPrefix request.prefixDigest envelope
                || required.Value.Contains envelope.startIndex)

    let preservesReasoning hasReasoning configuration (request: TurnRequest) coveredItems =
        let current = reasoningReplay configuration request None
        let measured = reasoningReplay configuration request (Some coveredItems)

        request.envelopes
        |> List.forall (fun envelope ->
            envelope.startIndex >= coveredItems
            || measured envelope = current envelope
            || not (hasReasoning envelope))
