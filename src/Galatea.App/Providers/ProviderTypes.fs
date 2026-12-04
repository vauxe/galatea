namespace Galatea.App.Providers

open System
open System.Net.Http
open System.Text.Json
open System.Text.Json.Nodes
open Galatea.App.Common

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

    let defaultBaseUrl (kind: ProviderKind) = kind.defaultBaseUrl

    let normalizeEndpoint = ProviderKind.normalizeEndpoint

    let isDefaultEndpoint kind endpoint = endpoint = defaultBaseUrl kind

    let apiBase kind endpoint =
        if
            kind = ProviderKind.Anthropic
            && ProviderKind.matchesOfficialEndpoint endpoint kind.defaultBaseUrl
        then
            kind.defaultBaseUrl + "/v1"
        else
            endpoint

[<RequireQualifiedAccess>]
type ProviderAuth =
    | ApiKeyEnv of string
    | ApiKeyFile of string
    | ChatGptAuthFile of string

type ProviderDefinition =
    {
        kind: ProviderKind
        baseUrl: string
        auth: ProviderAuth
    }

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
    member this.auth = this.definition.auth

    member this.isDefaultEndpoint = ProviderKinds.isDefaultEndpoint this.kind this.baseUrl

    member this.keyEnvironment =
        match this.auth with
        | ProviderAuth.ApiKeyEnv name -> Some name
        | _ -> None

    member this.keyFile =
        match this.auth with
        | ProviderAuth.ApiKeyFile path -> Some path
        | _ -> None

    member this.authFile =
        match this.auth with
        | ProviderAuth.ChatGptAuthFile path -> Some path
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

    let totalWindow item =
        let positive name =
            field name item
            |> Option.bind (fun value ->
                if value.ValueKind = JsonValueKind.Number then
                    match value.TryGetInt64() with
                    | true, n when n > 0L -> Some n
                    | _ -> None
                else
                    None)

        positive "context_window"
        |> Option.orElseWith (fun () -> positive "context_length")

    let private supported value =
        field "supported" value |> Option.map _.ValueKind

    let effortLevels tiers item =
        let effort = field "capabilities" item |> Option.bind (field "effort")

        match effort |> Option.bind supported with
        | Some JsonValueKind.False -> Some []
        | Some JsonValueKind.True ->
            tiers
            |> List.filter (fun tier ->
                let flag = effort |> Option.bind (field tier) |> Option.bind supported
                flag = Some JsonValueKind.True)
            |> Some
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

    let node (fields: (string * (JsonNode | null)) list) =
        let value = JsonObject()

        for key, content in fields do
            value[key] <- content

        value

    let text value : JsonNode = JsonValue.Create(value: string)

    let number value : JsonNode = JsonValue.Create(value: int64)
    let boolean value : JsonNode = JsonValue.Create(value: bool)

    let array (values: JsonNode list) : JsonNode =
        let array = JsonArray()

        for value in values do
            array.Add value

        array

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

    let tryString (node: JsonNode | null) =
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
            && (dialect <> ProviderDialect.Messages
                || not (value.ContainsKey "anyOf")
                || not (value.ContainsKey "type" || value.ContainsKey "properties"))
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
