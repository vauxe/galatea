namespace Galatea.App.Providers

open System
open System.Net.Http
open System.Text.Json
open System.Text.Json.Nodes
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow

type internal DiscoveredModel =
    {
        available: AvailableModel
        supportsImages: bool option
    }

[<RequireQualifiedAccess>]
type DiscoveryIdentity =
    | ApiKey of ContentDigest
    | ChatGpt of clientId: string * subject: string

    static member ofApiKey key =
        DiscoveryIdentity.ApiKey(ContentDigest.compute (Utf8.encode key))

[<RequireQualifiedAccess>]
type internal StreamEnd =
    | Complete
    | Done
    | Eof

[<RequireQualifiedAccess>]
type ProviderDialect =
    | Responses
    | Chat
    | Messages

module internal ProviderDialect =
    let key =
        function
        | ProviderDialect.Responses -> "responses"
        | ProviderDialect.Messages -> "messages"
        | ProviderDialect.Chat -> "chat"


    let path =
        function
        | ProviderDialect.Responses -> "/responses"
        | ProviderDialect.Messages -> "/messages"
        | ProviderDialect.Chat -> "/chat/completions"

module internal ProviderKinds =
    let isSubscription kind = kind = ProviderKind.ChatGpt

    let dialect =
        function
        | ProviderKind.OpenAi
        | ProviderKind.ChatGpt -> ProviderDialect.Responses
        | ProviderKind.Anthropic -> ProviderDialect.Messages
        | ProviderKind.OpenAiCompat -> ProviderDialect.Chat

    let isDefaultEndpoint = ProviderKind.isDefaultEndpoint

    let apiKeyHeaders (kind: ProviderKind) endpoint (key: string) =
        let bearer = "Authorization", "Bearer " + key

        if kind = ProviderKind.Anthropic then
            let auth =
                if isDefaultEndpoint kind endpoint then
                    bearer
                else
                    "x-api-key", key

            [ auth; "anthropic-version", "2026-10-21" ]
        else
            [ bearer ]

    let apiBase kind endpoint =
        let matches = ProviderKind.matchesOfficialEndpoint endpoint

        if kind = ProviderKind.Anthropic && matches kind.defaultBaseUrl then
            kind.defaultBaseUrl + "/v1"
        elif kind = ProviderKind.Anthropic && matches ProviderPresets.deepSeekMessagesBase then
            ProviderPresets.deepSeekMessagesBase + "/v1"
        else
            endpoint

[<RequireQualifiedAccess>]
type ProviderDefinition =
    | ApiKey of dialect: ApiKeyDialect * endpoint: string * source: CredentialSource
    | ChatGpt of endpoint: string * authFile: string

    member this.kind =
        match this with
        | ProviderDefinition.ApiKey(dialect, _, _) -> dialect.kind
        | ProviderDefinition.ChatGpt _ -> ProviderKind.ChatGpt

    member this.baseUrl =
        match this with
        | ProviderDefinition.ApiKey(_, endpoint, _) -> endpoint
        | ProviderDefinition.ChatGpt(endpoint, _) -> endpoint

    member this.toDto =
        match this with
        | ProviderDefinition.ApiKey(dialect, endpoint, source) ->
            Galatea.Protocol.ProviderDto.ApiKey(dialect, Some endpoint, source)
        | ProviderDefinition.ChatGpt(_, file) -> Galatea.Protocol.ProviderDto.ChatGpt(Some file)

[<RequireQualifiedAccess>]
type ContextWindow =
    | Explicit of int64
    | Automatic of int64

    member this.value =
        match this with
        | ContextWindow.Explicit n
        | ContextWindow.Automatic n -> n

type ProviderConfiguration =
    {
        provider: string
        definition: ProviderDefinition
        model: string
        maxOutputTokens: int64
        window: ContextWindow
        reasoningEffort: string option
        reasoningSummary: ReasoningSummary option
        maxResponseBytes: int
    }

    member this.contextWindow = this.window.value
    member this.kind = this.definition.kind
    member this.baseUrl = this.definition.baseUrl
    member this.isDefaultEndpoint = ProviderKinds.isDefaultEndpoint this.kind this.baseUrl

    member this.keyEnvironment =
        match this.definition with
        | ProviderDefinition.ApiKey(_, _, CredentialSource.Environment name) -> Some name
        | _ -> None

    member this.authFile =
        match this.definition with
        | ProviderDefinition.ChatGpt(_, path) -> Some path
        | _ -> None

module internal ProviderJson =
    let field (name: string) (value: JsonElement) =
        if value.ValueKind = JsonValueKind.Object then
            match value.TryGetProperty name with
            | true, found -> Some found
            | _ -> None
        else
            None

    let peekText name value =
        field name value |> Option.bind StrictJson.text

    let present name value =
        field name value
        |> Option.filter (fun found -> found.ValueKind <> JsonValueKind.Null)

    let optionalText name invalid value =
        present name value
        |> traverseOption (fun found ->
            match StrictJson.text found with
            | Some text -> Ok text
            | None -> Error(invalid ()))

    let tryInt64 (value: JsonElement) =
        if value.ValueKind = JsonValueKind.Number then
            match value.TryGetInt64() with
            | true, number -> Some number
            | _ -> None
        else
            None

    let tryItems (value: JsonElement) =
        if value.ValueKind = JsonValueKind.Array then
            Some(value.EnumerateArray() |> Seq.toList)
        else
            None

    let totalWindow item =
        let positive name =
            field name item
            |> Option.bind tryInt64
            |> Option.filter (fun number -> number > 0L)

        positive "context_window"
        |> Option.orElseWith (fun () -> positive "context_length")

    let private supported value =
        field "supported" value |> Option.map _.ValueKind

    let supportsImages item =
        match
            field "capabilities" item
            |> Option.bind (field "image_input")
            |> Option.bind supported
        with
        | Some JsonValueKind.True -> Some true
        | Some JsonValueKind.False -> Some false
        | _ ->
            field "input_modalities" item
            |> Option.orElseWith (fun () -> field "architecture" item |> Option.bind (field "input_modalities"))
            |> Option.bind (fun value ->
                if value.ValueKind = JsonValueKind.Array && value.GetArrayLength() > 0 then
                    let modes = value.EnumerateArray() |> Seq.choose StrictJson.text |> Seq.toList

                    if modes.Length = value.GetArrayLength() then
                        Some(List.contains "image" modes)
                    else
                        None
                else
                    None)

    let effortLevels tiers item =
        match field "capabilities" item |> Option.bind (field "effort") with
        | Some effort when supported effort = Some JsonValueKind.False -> Some []
        | Some effort when supported effort = Some JsonValueKind.True ->
            seq {
                for tier in tiers do
                    if field tier effort |> Option.bind supported = Some JsonValueKind.True then
                        yield tier

                for tier in effort.EnumerateObject() do
                    if
                        supported tier.Value = Some JsonValueKind.True
                        && StrictJson.validPropertyName tier
                    then
                        yield tier.Name
            }
            |> ModelReasoning.sanitizeLevels
            |> function
                | [] -> None
                | levels -> Some levels
        | _ -> None

    let advertisedLevels model =
        field "supported_reasoning_levels" model
        |> Option.filter (fun value -> value.ValueKind = JsonValueKind.Array)
        |> Option.map (fun value ->
            value.EnumerateArray()
            |> Seq.choose (fun tier -> StrictJson.text tier |> Option.orElseWith (fun () -> peekText "effort" tier))
            |> ModelReasoning.sanitizeLevels)

    let defaultLevel model =
        peekText "default_reasoning_level" model
        |> Option.toList
        |> ModelReasoning.sanitizeLevels
        |> List.tryHead

    let discoveredModel item slug name levels defaultLevel : DiscoveredModel =
        {
            available =
                {
                    slug = slug
                    display_name = name
                    reasoning_levels = levels
                    context_window = totalWindow item
                    default_reasoning_level = defaultLevel
                }
            supportsImages = supportsImages item
        }

    let node (fields: (string * (JsonNode | null)) list) =
        let value = JsonObject()

        for key, content in fields do
            value[key] <- content

        value

    let text value : JsonNode = JsonValue.Create(value: string)

    let objectNode (value: JsonElement) = JsonObject.Create value |> nonNull

    let valueNode (value: JsonElement) : JsonNode | null =
        match value.ValueKind with
        | JsonValueKind.Object -> objectNode value
        | JsonValueKind.Array -> JsonArray.Create value
        | _ -> JsonValue.Create value

    let private strictKeywords =
        set
            [
                "type"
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
                "minItems"
            ]

    let private strictOpenAiKeywords =
        set
            [
                "pattern"
                "minimum"
                "maximum"
                "exclusiveMinimum"
                "exclusiveMaximum"
                "multipleOf"
                "maxItems"
            ]

    let private strictFormats =
        set
            [
                "date-time"
                "time"
                "date"
                "duration"
                "email"
                "hostname"
                "ipv4"
                "ipv6"
                "uuid"
            ]

    let private arrayForAll check =
        function
        | None -> true
        | Some(value: JsonElement) when value.ValueKind = JsonValueKind.Null -> true
        | Some value when value.ValueKind = JsonValueKind.Array -> value.EnumerateArray() |> Seq.forall check
        | Some _ -> false

    let private isScalar (value: JsonElement) =
        value.ValueKind <> JsonValueKind.Array
        && value.ValueKind <> JsonValueKind.Object

    let private nonNullField key value =
        field key value
        |> Option.filter (fun item -> item.ValueKind <> JsonValueKind.Null)

    // Validate the declared contract and count the applicable dialect's limits in the same traversal.
    let private strictCosts dialect fineTuned (schema: JsonElement) =
        let messages = dialect = ProviderDialect.Messages
        let mutable properties = 0
        let mutable enumValues = 0
        let mutable characters = 0
        let mutable optional = 0
        let mutable unions = 0

        let stringLength value =
            StrictJson.text value |> Option.map _.Length |> Option.defaultValue 0

        let arrayField =
            Option.exists (fun (value: JsonElement) -> value.ValueKind = JsonValueKind.Array)

        let countProperty (required: Set<string>) (name: string) =
            if messages then
                if not (required.Contains name) then
                    optional <- optional + 1
            else
                properties <- properties + 1
                characters <- characters + name.Length

        let rec visit depth (value: JsonElement) =
            if value.ValueKind <> JsonValueKind.Object then
                false
            else
                let fields = field "properties" value
                let types = field "type" value
                let choices = field "anyOf" value
                let enum = field "enum" value
                let constant = field "const" value
                let items = nonNullField "items" value

                let hasType name =
                    match types with
                    | Some kinds when kinds.ValueKind = JsonValueKind.Array ->
                        kinds.EnumerateArray()
                        |> Seq.exists (fun kind -> StrictJson.text kind = Some name)
                    | Some kind -> StrictJson.text kind = Some name
                    | None -> false

                let objectType = hasType "object"

                let objectDepth =
                    if fields |> Option.exists (fun fields -> fields.ValueKind = JsonValueKind.Object) then
                        depth + 1
                    else
                        depth

                let objects =
                    match fields with
                    | Some fields when fields.ValueKind = JsonValueKind.Object && (messages || objectType) ->
                        let required =
                            match nonNullField "required" value with
                            | None -> Some Set.empty
                            | Some values when values.ValueKind = JsonValueKind.Array ->
                                let names = values.EnumerateArray() |> Seq.choose StrictJson.text |> Seq.toArray

                                if names.Length = values.GetArrayLength() then
                                    Some(Set.ofArray names)
                                else
                                    None
                            | Some _ -> None

                        let names = fields.EnumerateObject() |> Seq.map _.Name |> Set.ofSeq

                        let closed =
                            field "additionalProperties" value
                            |> Option.exists (fun flag -> flag.ValueKind = JsonValueKind.False)

                        match required with
                        | Some required when
                            closed
                            && (if messages then
                                    Set.isSubset required names
                                else
                                    required = names)
                            ->
                            fields.EnumerateObject()
                            |> Seq.forall (fun property ->
                                countProperty required property.Name
                                visit objectDepth property.Value)
                        | _ -> false
                    | Some _ when not messages -> false
                    | _ -> not objectType

                let valid =
                    objects
                    && (messages || types.IsSome || choices.IsSome || enum.IsSome || constant.IsSome)
                    && (not messages || choices.IsNone || (types.IsNone && fields.IsNone))
                    && arrayForAll (visit objectDepth) choices
                    && (value.EnumerateObject()
                        |> Seq.forall (fun property ->
                            (Set.contains property.Name strictKeywords
                             && (not fineTuned || (property.Name <> "format" && property.Name <> "minItems")))
                            || (not messages && not fineTuned && Set.contains property.Name strictOpenAiKeywords)))
                    && arrayForAll isScalar enum
                    && (constant |> Option.forall isScalar)
                    && (nonNullField "format" value
                        |> Option.forall (fun item ->
                            StrictJson.text item
                            |> Option.exists (fun format ->
                                Set.contains format strictFormats || (messages && format = "uri"))))
                    && (not messages
                        || (nonNullField "minItems" value
                            |> Option.forall (fun item -> let raw = item.GetRawText() in raw = "0" || raw = "1")))
                    && (messages || not (hasType "array") || items.IsSome)
                    && (items |> Option.forall (visit objectDepth))

                if not valid then
                    false
                elif messages then
                    if arrayField types || arrayField choices then
                        unions <- unions + 1

                    true
                else
                    let enumFits =
                        match enum with
                        | Some values when values.ValueKind = JsonValueKind.Array ->
                            let count = values.GetArrayLength()
                            let length = values.EnumerateArray() |> Seq.sumBy stringLength
                            enumValues <- enumValues + count
                            characters <- characters + length
                            count <= 250 || length <= 15000
                        | _ -> true

                    constant
                    |> Option.iter (fun item -> characters <- characters + stringLength item)

                    enumFits && objectDepth <= 10

        if
            schema.ValueKind = JsonValueKind.Object
            && peekText "type" schema = Some "object"
            && (field "anyOf" schema).IsNone
            && visit 0 schema
            && (messages || (properties <= 5000 && enumValues <= 1000 && characters <= 120000))
        then
            Some(optional, unions)
        else
            None

    let strictMessagesCosts schema =
        strictCosts ProviderDialect.Messages false schema

    let supportsStrict dialect fineTuned schema =
        strictCosts dialect fineTuned schema |> Option.isSome

module internal ProviderClient =
    // Provider POSTs do not legitimately redirect. Following a 3xx could forward the request body and custom
    // authorization headers to another origin. Automatic response decompression matches ordinary HTTP clients.
    let http =
        new HttpClient(
            new SocketsHttpHandler(
                PooledConnectionLifetime = TimeSpan.FromMinutes 2.0,
                ConnectTimeout = TimeSpan.FromSeconds 10.0,
                AllowAutoRedirect = false,
                UseCookies = false,
                AutomaticDecompression = Net.DecompressionMethods.All
            ),
            Timeout = Threading.Timeout.InfiniteTimeSpan
        )
