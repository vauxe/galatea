namespace Galatea.App.Common

open System
open System.Text
open System.Text.Json

module ModelReasoning =
    let isEffort (value: string) =
        not (String.IsNullOrWhiteSpace value)
        && not (
            String.Equals(value.Trim(), "default", StringComparison.OrdinalIgnoreCase)
            || String.Equals(value.Trim(), "auto", StringComparison.OrdinalIgnoreCase)
        )

    let sanitizeLevels (values: string seq) =
        values
        |> Seq.filter (fun value ->
            isEffort value
            && not (Seq.exists Char.IsControl value)
            && Encoding.UTF8.GetByteCount value <= 64)
        |> Seq.distinct
        |> Seq.truncate 16
        |> Seq.toList

    let chooseDefault levels preferred =
        preferred
        |> Option.filter (fun value -> List.contains value levels)
        |> Option.orElseWith (fun () -> [ "medium"; "high" ] |> List.tryFind (fun value -> List.contains value levels))
        |> Option.orElseWith (fun () -> List.tryHead levels)

    let resolve liveLevels liveDefault kind endpoint (model: string) =
        match ModelRegistry.reasoning kind endpoint model, liveLevels with
        | (ReasoningSupport.Supported(_, "default") as known), Some []
        | known, None -> known
        | known, Some raw ->
            let levels = sanitizeLevels raw

            let preferred =
                match known with
                | ReasoningSupport.Supported(_, preferred) -> liveDefault |> Option.orElse (Some preferred)
                | _ -> liveDefault

            chooseDefault levels preferred
            |> Option.map (fun level -> ReasoningSupport.Supported(levels, level))
            |> Option.defaultValue ReasoningSupport.Unsupported

type AvailableModel =
    {
        slug: string
        display_name: string
        reasoning_levels: string list option
        context_window: int64 option
        default_reasoning_level: string option
    }

module AvailableModel =
    let codec: JsonCodec.Codec<AvailableModel> =
        JsonCodec.record (fun slug display_name reasoning_levels context_window default_reasoning_level ->
            {
                slug = slug
                display_name = display_name
                reasoning_levels = reasoning_levels
                context_window = context_window
                default_reasoning_level = default_reasoning_level
            })
        |> JsonCodec.req "slug" JsonCodec.string (fun (x: AvailableModel) -> x.slug)
        |> JsonCodec.req "display_name" JsonCodec.string _.display_name
        |> JsonCodec.opt "reasoning_levels" (JsonCodec.list JsonCodec.string) _.reasoning_levels
        |> JsonCodec.opt "context_window" JsonCodec.int64 _.context_window
        |> JsonCodec.opt "default_reasoning_level" JsonCodec.string _.default_reasoning_level
        |> JsonCodec.objectCodec

    let bounded (project: 'a -> AvailableModel) (models: 'a seq) =
        let valid limit value =
            not (String.IsNullOrWhiteSpace value || Seq.exists Char.IsControl value)
            && Encoding.UTF8.GetByteCount value <= limit

        let mutable usedBytes = 2

        models
        |> Seq.filter (fun item ->
            let model = project item
            valid 256 model.slug && valid 512 model.display_name)
        |> Seq.distinctBy (fun item -> (project item).slug)
        |> Seq.truncate 1000
        |> Seq.takeWhile (fun item ->
            // Reserve room for the IPC envelope using the escaped model payload size.
            usedBytes <- usedBytes + 1 + (JsonCodec.encodeToBytes codec (project item)).Length
            usedBytes <= 768 * 1024)
        |> Seq.toList

    let matches (query: string) (slug: string) (name: string) =
        slug.Contains(query, StringComparison.OrdinalIgnoreCase)
        || name.Contains(query, StringComparison.OrdinalIgnoreCase)

    let reasoning (live: AvailableModel option) =
        ModelReasoning.resolve (live |> Option.bind _.reasoning_levels) (live |> Option.bind _.default_reasoning_level)
