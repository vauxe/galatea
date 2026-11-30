namespace Galatea.App.Providers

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

                let images =
                    model.GetProperty("input_modalities").EnumerateArray()
                    |> Seq.exists (fun modality -> modality.GetString() = "image")

                name, (images, model.GetProperty("supports_image_detail_original").GetBoolean()))
            |> Map.ofSeq

    let imageDetail (configuration: ProviderConfiguration) model =
        if
            configuration.isDefaultEndpoint
            && configuration.kind <> Galatea.App.Common.ProviderKind.Anthropic
        then
            match catalog.Value.TryFind model with
            | Some(false, _) -> None
            | Some(true, true) -> Some "original"
            | _ -> Some "high"
        else
            Some "high"
