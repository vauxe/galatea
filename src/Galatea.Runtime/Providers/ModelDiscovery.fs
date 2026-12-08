namespace Galatea.App.Providers

open System
open System.IO
open System.Net.Http
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea.App.Common

/// The bounded GET and failure text that API-key model discovery shares across vendors.
module internal ModelDiscovery =
    /// Runs `query` under a 15-second deadline. Failures name the vendor `prefix`; caller cancellation propagates.
    let run (prefix: string) (cancellation: CancellationToken) (query: CancellationToken -> Task<Result<'a, string>>) =
        task {
            use deadline = CancellationTokenSource.CreateLinkedTokenSource cancellation
            deadline.CancelAfter(TimeSpan.FromSeconds 15.)

            try
                return! query deadline.Token
            with
            | :? OperationCanceledException when not cancellation.IsCancellationRequested ->
                return Error(prefix + " timed out.")
            | :? JsonException -> return Error(prefix + " returned invalid JSON.")
            | :? InvalidDataException as error -> return Error error.Message
            | :? FormatException -> return Error "Invalid model discovery URL or credential."
            | :? HttpRequestException
            | :? IOException -> return Error "Could not reach the model discovery endpoint."
        }

    /// GETs one JSON document of at most `limit` bytes; returns what `read` takes from it and the body size.
    let getJson
        (client: HttpClient)
        (prefix: string)
        (url: string)
        (headers: (string * string) list)
        limit
        (read: JsonElement -> 'a)
        (cancellation: CancellationToken)
        =
        task {
            use request = new HttpRequestMessage(HttpMethod.Get, url)

            for name, value in headers do
                request.Headers.Add(name, value)

            use! response =
                client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation)

            if response.IsSuccessStatusCode then
                let! body = HttpBody.readUtf8 limit response.Content cancellation
                use document = JsonDocument.Parse body
                return Ok(read document.RootElement, Utf8.byteCount body)
            else
                return Error($"{prefix} returned HTTP {(int response.StatusCode)}.")
        }

module internal AnthropicModels =
    let private prefix = "Anthropic model discovery"

    let parseModels root =
        let parse item =
            match ProviderJson.peekText "id" item with
            | None -> Error "Missing Anthropic model ID."
            | Some slug ->
                Ok
                    {
                        available =
                            {
                                slug = slug
                                display_name = ProviderJson.peekText "display_name" item |> Option.defaultValue slug
                                reasoning_levels =
                                    ProviderJson.effortLevels (ReasoningEffort.advertisedBy ProviderKind.Anthropic) item
                                context_window = ProviderJson.totalWindow item
                                default_reasoning_level = None
                            }
                        supportsImages = ProviderJson.supportsImages item
                    }

        match ProviderJson.field "data" root with
        | Some items when items.ValueKind = JsonValueKind.Array ->
            items.EnumerateArray()
            |> Seq.toList
            |> ResultWorkflow.traverse parse
            |> Result.map (AvailableModel.bounded _.available)
        | _ -> Error "Expected an Anthropic model list."

    let private readPage (client: HttpClient) (url: string) headers remaining cancellation =
        let read root =
            let next =
                match ProviderJson.field "has_more" root with
                | Some flag when flag.ValueKind = JsonValueKind.True ->
                    ProviderJson.peekText "last_id" root
                    |> Option.filter (String.IsNullOrWhiteSpace >> not)
                | _ -> None

            parseModels root |> Result.map (fun models -> models, next)

        task {
            let! page =
                ModelDiscovery.getJson client prefix url headers remaining read cancellation

            return
                page
                |> Result.bind (fun (parsed, bytes) ->
                    parsed |> Result.map (fun (models, next) -> models, next, remaining - bytes))
        }

    let queryModelsWith (client: HttpClient) (baseUrl: string) (apiKey: string) (cancellation: CancellationToken) =
        let headers = ProviderKinds.apiKeyHeaders ProviderKind.Anthropic baseUrl apiKey
        let url = baseUrl.TrimEnd('/') + "/models?limit=100"

        let rec collect token suffix seen remaining models =
            task {
                let! page = readPage client (url + suffix) headers remaining token

                match page with
                | Error reason -> return Error reason
                | Ok(items, cursor, budget) ->
                    let models =
                        AvailableModel.bounded _.available (Seq.append models items)
                        |> List.truncate 200

                    match cursor with
                    | Some id when models.Length < 200 && Set.count seen < 4 && not (Set.contains id seen) ->
                        if budget = 0 then
                            return Error "Anthropic model discovery exceeded the response size limit."
                        else
                            return!
                                collect token ("&after_id=" + Uri.EscapeDataString id) (Set.add id seen) budget models
                    | _ -> return Ok models
            }

        ModelDiscovery.run prefix cancellation (fun token -> collect token "" Set.empty (1024 * 1024) [])

    let queryModels = queryModelsWith ProviderClient.http

module internal OpenAiModels =
    let private prefix = "Model discovery"

    let private utilities =
        [
            "text-embedding-"
            "tts-"
            "whisper-"
            "dall-e-"
            "omni-moderation-"
            "text-moderation-"
            "gpt-image-"
            "sora-"
            "chatgpt-image-"
            "gpt-realtime"
            "gpt-transcribe"
            "gpt-live"
            "gpt-audio"
            "gpt-4o-transcribe"
            "gpt-4o-mini-transcribe"
            "gpt-4o-mini-tts"
        ]

    let private reasoning item =
        ProviderJson.advertisedLevels item
        |> Option.orElseWith (fun () ->
            ProviderJson.effortLevels (ReasoningEffort.advertisedBy ProviderKind.OpenAi) item)
        |> Option.orElseWith (fun () ->
            match ProviderJson.field "supported_parameters" item with
            | Some parameters when parameters.ValueKind = JsonValueKind.Array ->
                let advertisesReasoning =
                    parameters.EnumerateArray()
                    |> Seq.choose StrictJson.text
                    |> Seq.exists (fun name ->
                        String.Equals(name, "reasoning", StringComparison.OrdinalIgnoreCase)
                        || String.Equals(name, "reasoning_effort", StringComparison.OrdinalIgnoreCase)
                        || String.Equals(name, "include_reasoning", StringComparison.OrdinalIgnoreCase))

                if advertisesReasoning then None else Some []
            | _ -> None)

    let parseModels endpoint root =
        let officialOpenAi =
            ProviderKind.matchesOfficialEndpoint endpoint ProviderKind.OpenAi.defaultBaseUrl

        let gemini =
            ProviderPresets.officialCompatibleAt (Some endpoint) = Some ProviderPresets.gemini

        let parse item =
            let text field =
                ProviderJson.peekText field item
                |> Option.filter (String.IsNullOrWhiteSpace >> not)

            text "id"
            |> Option.orElseWith (fun () -> text "slug")
            |> Option.map (fun id ->
                let slug =
                    if gemini && id.StartsWith("models/", StringComparison.OrdinalIgnoreCase) then
                        id.Substring("models/".Length)
                    else
                        id

                {
                    available =
                        {
                            slug = slug
                            display_name =
                                text "display_name"
                                |> Option.orElseWith (fun () -> text "name")
                                |> Option.defaultValue slug
                            reasoning_levels = reasoning item
                            context_window = ProviderJson.totalWindow item
                            default_reasoning_level = ProviderJson.defaultLevel item
                        }
                    supportsImages = ProviderJson.supportsImages item
                })

        match
            ProviderJson.field "data" root
            |> Option.orElseWith (fun () -> ProviderJson.field "models" root)
        with
        | Some items when items.ValueKind = JsonValueKind.Array ->
            let visible model =
                not officialOpenAi
                || not (
                    utilities
                    |> List.exists (fun prefix ->
                        model.available.slug.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                )

            Ok(
                items.EnumerateArray()
                |> Seq.choose parse
                |> Seq.filter visible
                |> AvailableModel.bounded _.available
            )
        | _ -> Error "Expected a model list under data or models."

    let queryModelsWith (client: HttpClient) (baseUrl: string) (apiKey: string) (cancellation: CancellationToken) =
        let headers =
            if String.IsNullOrWhiteSpace apiKey then
                []
            else
                [ "Authorization", "Bearer " + apiKey ]

        ModelDiscovery.run prefix cancellation (fun token ->
            task {
                let! page =
                    ModelDiscovery.getJson
                        client
                        prefix
                        (baseUrl.TrimEnd('/') + "/models")
                        headers
                        (4 * 1024 * 1024)
                        (parseModels baseUrl)
                        token

                return page |> Result.bind fst
            })

    let queryModels = queryModelsWith ProviderClient.http

module internal ApiKeyModels =
    let query (dialect: ApiKeyDialect) endpoint secret cancellation =
        let baseUrl = ProviderKinds.apiBase dialect.kind endpoint

        match dialect with
        | ApiKeyDialect.Anthropic -> AnthropicModels.queryModels baseUrl secret cancellation
        | ApiKeyDialect.OpenAi
        | ApiKeyDialect.OpenAiCompat -> OpenAiModels.queryModels baseUrl secret cancellation
