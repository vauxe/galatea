namespace Galatea.App.Providers

open Galatea.App.Common
open System.Text.Json

/// Model choices and image capability resolution from the bundled OpenAI model catalog.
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

    let private usesCatalog =
        function
        | ProviderKind.Responses
        | ProviderKind.ChatGpt
        | ProviderKind.Chat -> true
        | _ -> false

    let modelChoices kind =
        if usesCatalog kind then
            catalog.Value |> Map.keys |> List.ofSeq
        else
            []

    let image (configuration: ProviderConfiguration) model =
        let acceptsImages, supportsOriginal =
            if
                configuration.baseUrl.TrimEnd('/') = "https://api.openai.com/v1"
                && usesCatalog configuration.kind
            then
                Map.tryFind model catalog.Value |> Option.defaultValue (true, false)
            else
                configuration.kind <> ProviderKind.Stub, false

        acceptsImages,
        acceptsImages
        && ProviderKinds.dialect configuration.kind = Some ProviderDialect.Responses
        && supportsOriginal
