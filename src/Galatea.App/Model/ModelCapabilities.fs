namespace Galatea.App

open System.Text.Json
open Galatea.Core

/// Image capability defaults from the bundled OpenAI model catalog, with explicit overrides.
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

                let image =
                    model.GetProperty("input_modalities").EnumerateArray()
                    |> Seq.exists (fun modality -> modality.GetString() = "image")

                name, (image, model.GetProperty("supports_image_detail_original").GetBoolean()))
            |> Map.ofSeq

    let image (configuration: ProviderConfiguration) model =
        let known =
            if
                configuration.baseUrl.TrimEnd('/') = "https://api.openai.com/v1"
                && (configuration.kind = ProviderKind.Responses
                    || configuration.kind = ProviderKind.ChatGpt
                    || configuration.kind = ProviderKind.Chat)
            then
                Map.tryFind model catalog.Value
            else
                None

        // Missing modality metadata permits image input, as in Codex's legacy fallback.
        let acceptsImages, supportsOriginal =
            known |> Option.defaultValue (configuration.kind <> ProviderKind.Stub, false)

        let input =
            configuration.capabilities.imageInput |> Option.defaultValue acceptsImages

        let original =
            input
            && ProviderKind.dialect configuration.kind = ProviderDialect.Responses
            && (configuration.capabilities.imageDetailOriginal
                |> Option.defaultValue supportsOriginal)

        input, original

    let imageDetailPolicy configuration model =
        let _, supportsOriginal = image configuration model

        if not supportsOriginal then
            ImageDetailPolicy.HighOnly
        elif configuration.capabilities.unifiedImageBudget then
            ImageDetailPolicy.Original
        else
            ImageDetailPolicy.PerImage
