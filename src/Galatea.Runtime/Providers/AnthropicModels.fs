namespace Galatea.App.Providers

open System
open System.IO
open System.Net.Http
open System.Text.Json
open System.Threading
open Galatea.App.Common

module internal AnthropicModels =
    let parseModels root =
        let parse item =
            match ProviderJson.peekText "id" item with
            | None -> Error "Missing Anthropic model ID."
            | Some slug ->
                Ok
                    {
                        slug = slug
                        display_name = ProviderJson.peekText "display_name" item |> Option.defaultValue slug
                        reasoning_levels =
                            ProviderJson.effortLevels (ReasoningEffort.advertisedBy ProviderKind.Anthropic) item
                        context_window = ProviderJson.totalWindow item
                        default_reasoning_level = None
                    }

        match ProviderJson.field "data" root with
        | Some items when items.ValueKind = JsonValueKind.Array ->
            items.EnumerateArray()
            |> Seq.toList
            |> ResultWorkflow.traverse parse
            |> Result.map AvailableModel.bounded
        | _ -> Error "Expected an Anthropic model list."

    let private readPage (client: HttpClient) (url: string) (apiKey: string) remaining cancellation =
        task {
            use request = new HttpRequestMessage(HttpMethod.Get, url)
            request.Headers.Add("x-api-key", apiKey)
            request.Headers.Add("anthropic-version", "2023-06-01")

            use! response =
                client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation)

            if response.IsSuccessStatusCode then
                let! body = HttpBody.readUtf8 remaining response.Content cancellation
                use document = JsonDocument.Parse body
                let root = document.RootElement

                let next =
                    match ProviderJson.field "has_more" root with
                    | Some flag when flag.ValueKind = JsonValueKind.True ->
                        ProviderJson.peekText "last_id" root
                        |> Option.filter (String.IsNullOrWhiteSpace >> not)
                    | _ -> None

                return
                    parseModels root
                    |> Result.map (fun models -> models, next, remaining - Utf8.byteCount body)
            else
                return Error($"Anthropic model discovery returned HTTP {(int response.StatusCode)}.")
        }

    let queryModelsWith (client: HttpClient) (baseUrl: string) (apiKey: string) (cancellation: CancellationToken) =
        let url = baseUrl.TrimEnd('/') + "/models?limit=100"

        let rec collect token suffix seen remaining models =
            task {
                let! page = readPage client (url + suffix) apiKey remaining token

                match page with
                | Error reason -> return Error reason
                | Ok(items, cursor, budget) ->
                    let models = AvailableModel.bounded (Seq.append models items) |> List.truncate 200

                    match cursor with
                    | Some id when models.Length < 200 && Set.count seen < 4 && not (Set.contains id seen) ->
                        if budget = 0 then
                            return Error "Anthropic model discovery exceeded the response size limit."
                        else
                            return!
                                collect token ("&after_id=" + Uri.EscapeDataString id) (Set.add id seen) budget models
                    | _ -> return Ok models
            }

        task {
            use deadline = CancellationTokenSource.CreateLinkedTokenSource cancellation
            deadline.CancelAfter(TimeSpan.FromSeconds 15.)

            try
                return! collect deadline.Token "" Set.empty (1024 * 1024) []
            with
            | :? OperationCanceledException when not cancellation.IsCancellationRequested ->
                return Error "Anthropic model discovery timed out."
            | :? FormatException
            | :? HttpRequestException
            | :? InvalidDataException
            | :? IOException
            | :? JsonException -> return Error "Anthropic model discovery failed."
        }

    let queryModels = queryModelsWith ProviderClient.http
