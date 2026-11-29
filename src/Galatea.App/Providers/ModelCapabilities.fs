namespace Galatea.App.Providers

open Galatea.App.Common
open System.Text.Json

/// Image capability resolution from the bundled OpenAI model catalog.
module internal ModelCapabilities =
    let private catalog =
        lazy
            use stream =
                typeof<ProviderConfiguration>.Assembly.GetManifestResourceStream("Galatea.models.json")
                |> nonNull

            use document = JsonDocument.Parse stream

            document.RootElement.GetProperty("models").EnumerateArray()
            |> Seq.map (fun model ->
                let name = model.GetProperty("slug").GetString() |> nonNull

                name, model.GetProperty("supports_image_detail_original").GetBoolean())
            |> Map.ofSeq

    let private usesCatalog =
        function
        | ProviderKind.OpenAi
        | ProviderKind.ChatGpt
        | ProviderKind.OpenAiCompat -> true
        | _ -> false

    let supportsOriginalDetail (configuration: ProviderConfiguration) model =
        configuration.baseUrl.TrimEnd('/') = "https://api.openai.com/v1"
        && usesCatalog configuration.kind
        && ProviderKinds.dialect configuration.kind = ProviderDialect.Responses
        && (Map.tryFind model catalog.Value |> Option.defaultValue false)
