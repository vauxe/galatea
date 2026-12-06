namespace Galatea.App.Providers

open Galatea.App.Common

/// Image capability resolution from the bundled OpenAI model catalog.
module internal ModelCapabilities =
    let private catalog =
        lazy
            ModelRegistry.catalogModels
            |> Seq.map (fun model -> model.slug, (model.acceptsImages, model.originalImageDetail))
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
