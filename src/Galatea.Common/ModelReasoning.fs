namespace Galatea.App.Common

open System
open System.Text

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

    let forModel
        (live: AvailableModel option)
        (kind: ProviderKind)
        (endpoint: string option)
        (model: string)
        : ReasoningSupport =
        resolve
            (live |> Option.bind _.reasoning_levels)
            (live |> Option.bind _.default_reasoning_level)
            kind
            endpoint
            model
