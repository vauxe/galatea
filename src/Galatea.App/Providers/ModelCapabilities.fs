namespace Galatea.App.Providers

open System.Text.Json
open Galatea.App.Common

/// Image capability resolution from the bundled OpenAI model catalog and provider kind.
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
        let acceptsImages, supportsOriginal =
            if
                configuration.baseUrl.TrimEnd('/') = "https://api.openai.com/v1"
                && (configuration.kind = ProviderKind.Responses
                    || configuration.kind = ProviderKind.ChatGpt
                    || configuration.kind = ProviderKind.Chat)
            then
                Map.tryFind model catalog.Value |> Option.defaultValue (true, false)
            else
                configuration.kind <> ProviderKind.Stub, false

        acceptsImages,
        acceptsImages
        && ProviderKind.dialect configuration.kind = ProviderDialect.Responses
        && supportsOriginal

    let imageDetailPolicy configuration model =
        if snd (image configuration model) then
            ImageDetailPolicy.Original
        else
            ImageDetailPolicy.HighOnly
