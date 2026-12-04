module internal Galatea.App.Common.ModelCatalog

open System.Text.Json

type Model =
    {
        slug: string
        reasoningLevels: string list
        defaultReasoningLevel: string
        acceptsImages: bool
        originalImageDetail: bool
    }

let models =
    lazy
        use stream =
            typeof<Model>.Assembly.GetManifestResourceStream("Galatea.models.json")
            |> nonNull

        use document = JsonDocument.Parse stream

        document.RootElement.GetProperty("models").EnumerateArray()
        |> Seq.map (fun model ->
            {
                slug = model.GetProperty("slug").GetString() |> nonNull
                reasoningLevels =
                    model.GetProperty("supported_reasoning_levels").EnumerateArray()
                    |> Seq.map (fun level -> level.GetString() |> nonNull)
                    |> Seq.toList
                defaultReasoningLevel = model.GetProperty("default_reasoning_level").GetString() |> nonNull
                acceptsImages =
                    model.GetProperty("input_modalities").EnumerateArray()
                    |> Seq.exists (fun modality -> modality.GetString() = "image")
                originalImageDetail = model.GetProperty("supports_image_detail_original").GetBoolean()
            })
        |> Seq.toList
