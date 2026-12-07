namespace Galatea.App.Providers

open System
open System.IO
open System.Net.Http
open System.Text.Json
open System.Threading
open Galatea.App.Common

module internal OpenAiModels =
    let private utilities =
        [
            "text-embedding-"
            "tts-"
            "whisper-"
            "dall-e-"
            "omni-moderation-"
            "text-moderation-"
            "babbage-"
            "davinci-"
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
                        || String.Equals(name, "include_reasoning", StringComparison.OrdinalIgnoreCase))

                if advertisesReasoning then None else Some []
            | _ -> None)

    let parseModels officialOpenAi root =
        let parse item =
            let text field =
                ProviderJson.peekText field item
                |> Option.filter (String.IsNullOrWhiteSpace >> not)

            text "id"
            |> Option.orElseWith (fun () -> text "slug")
            |> Option.map (fun slug ->
                {
                    slug = slug
                    display_name =
                        text "display_name"
                        |> Option.orElseWith (fun () -> text "name")
                        |> Option.defaultValue slug
                    reasoning_levels = reasoning item
                    context_window = ProviderJson.totalWindow item
                    default_reasoning_level = ProviderJson.defaultLevel item
                })

        match
            ProviderJson.field "data" root
            |> Option.orElseWith (fun () -> ProviderJson.field "models" root)
        with
        | Some items when items.ValueKind = JsonValueKind.Array ->
            let models = items.EnumerateArray() |> Seq.choose parse

            let visible =
                if officialOpenAi then
                    let starts (slug: string) (prefix: string) =
                        slug.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)

                    models
                    |> Seq.filter (fun model -> not (List.exists (starts model.slug) utilities))
                    |> Seq.sortBy (fun model ->
                        let prefixes = [ "gpt-6"; "gpt-5"; "o4"; "o3"; "o1"; "gpt-4" ]

                        prefixes
                        |> List.tryFindIndex (starts model.slug)
                        |> Option.defaultValue prefixes.Length,
                        model.slug)
                else
                    models

            Ok(AvailableModel.bounded visible)
        | _ -> Error "Expected a model list under data or models."

    let queryModelsWith (client: HttpClient) (baseUrl: string) (apiKey: string) (cancellation: CancellationToken) =
        task {
            use deadline = CancellationTokenSource.CreateLinkedTokenSource cancellation
            deadline.CancelAfter(TimeSpan.FromSeconds 15.)

            try
                use request =
                    new HttpRequestMessage(HttpMethod.Get, baseUrl.TrimEnd('/') + "/models")

                if not (String.IsNullOrWhiteSpace apiKey) then
                    request.Headers.Add("Authorization", "Bearer " + apiKey)

                use! response =
                    client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)

                if response.IsSuccessStatusCode then
                    let! body = HttpBody.readUtf8 (4 * 1024 * 1024) response.Content deadline.Token
                    use document = JsonDocument.Parse body

                    return
                        parseModels
                            (ProviderKind.matchesOfficialEndpoint baseUrl ProviderKind.OpenAi.defaultBaseUrl)
                            document.RootElement
                else
                    return Error($"Model discovery returned HTTP {(int response.StatusCode)}.")
            with
            | :? OperationCanceledException when not cancellation.IsCancellationRequested ->
                return Error "Model discovery timed out."
            | :? JsonException -> return Error "Model discovery returned invalid JSON."
            | :? InvalidDataException as error -> return Error error.Message
            | :? FormatException -> return Error "Invalid model discovery URL or credential."
            | :? HttpRequestException
            | :? IOException -> return Error "Could not reach the model discovery endpoint."
        }

    let queryModels = queryModelsWith ProviderClient.http

module internal ApiKeyModels =
    let query (dialect: ApiKeyDialect) endpoint secret cancellation =
        let baseUrl = ProviderKinds.apiBase dialect.kind endpoint

        match dialect with
        | ApiKeyDialect.Anthropic -> AnthropicModels.queryModels baseUrl secret cancellation
        | ApiKeyDialect.OpenAi
        | ApiKeyDialect.OpenAiCompat -> OpenAiModels.queryModels baseUrl secret cancellation
