namespace Galatea.App.Common

open System
open System.Text
open System.Text.Json

[<RequireQualifiedAccess>]
type ReasoningSupport =
    | Supported of levels: string list * defaultLevel: string
    | Unsupported
    | Unknown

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

    let private catalog =
        lazy
            ModelCatalog.models.Value
            |> Seq.choose (fun model ->
                let levels = sanitizeLevels model.reasoningLevels

                chooseDefault levels (Some model.defaultReasoningLevel)
                |> Option.map (fun level -> model.slug.ToLowerInvariant(), (levels, level)))
            |> Map.ofSeq

    let private knownSupport kind endpoint (slug: string) =
        let name =
            match slug.Split('/', 2) with
            | [| ("openai" | "anthropic" | "google" | "deepseek" | "qwen" | "moonshotai" | "z-ai" | "x-ai"); model |] ->
                model
            | _ -> slug

        let starts (prefix: string) =
            name.StartsWith(prefix, StringComparison.Ordinal)

        let any = List.exists starts
        let standard = [ "low"; "medium"; "high" ]
        let optional = "none" :: standard

        let supported levels preferred =
            ReasoningSupport.Supported(levels, preferred)

        let openAi = kind <> ProviderKind.Anthropic
        let claude = kind = ProviderKind.Anthropic || kind = ProviderKind.OpenAiCompat

        let compatible vendor =
            kind = ProviderKind.OpenAiCompat
            && (ProviderPresets.savedCompatible "" endpoint
                |> Option.forall (fun preset -> preset.name = vendor))

        let dated prefix =
            starts (prefix + "-")
            && DateOnly.TryParseExact(
                name.Substring(prefix.Length + 1),
                "yyyy-MM-dd",
                Globalization.CultureInfo.InvariantCulture,
                Globalization.DateTimeStyles.None
               )
               |> fst

        let baseOrDated prefix = name = prefix || dated prefix
        let extended = standard @ [ "xhigh" ]
        let maximum = extended @ [ "max" ]
        let lowHighMax = [ "low"; "high"; "max" ]

        match catalog.Value.TryFind name with
        | Some(levels, preferred) when openAi -> supported levels preferred
        | _ when openAi && (baseOrDated "gpt-5.2-pro" || baseOrDated "gpt-5.4-pro") ->
            supported [ "medium"; "high"; "xhigh" ] "medium"
        | _ when openAi && baseOrDated "gpt-5-pro" -> supported [ "high" ] "high"
        | _ when
            openAi
            && [ "gpt-5.2"; "gpt-5.3"; "gpt-5.4" ]
               |> List.exists (fun prefix ->
                   name = prefix + "-codex"
                   || starts (prefix + "-codex-")
                   || baseOrDated (prefix + "-pro"))
            ->
            supported extended "medium"
        | _ when openAi && (baseOrDated "gpt-5.2" || baseOrDated "gpt-5.4") -> supported ("none" :: extended) "medium"
        | _ when openAi && starts "gpt-5.1" -> supported optional "medium"
        | _ when openAi && (name = "gpt-5" || any [ "gpt-5-mini"; "gpt-5-nano"; "gpt-5-2025" ]) ->
            supported ("minimal" :: standard) "medium"
        | _ when openAi && (name = "o1" || name = "o3" || any [ "o1-"; "o3-"; "o4-mini" ]) ->
            supported standard "medium"
        | _ when openAi && any [ "gpt-4"; "gpt-3.5" ] -> ReasoningSupport.Unsupported
        | _ when claude && any [ "claude-opus-5-5"; "claude-haiku-5-5" ] -> supported maximum "medium"
        | _ when claude && any [ "claude-sonnet-5-5"; "claude-opus-4-7" ] -> supported maximum "high"
        | _ when claude && starts "claude-opus-4-6" -> supported (standard @ [ "max" ]) "high"
        | _ when claude && any [ "claude-sonnet-4-6"; "claude-opus-4-5" ] -> supported standard "high"
        | _ when claude && any [ "claude-sonnet-4-5"; "claude-haiku-4-5"; "claude-3-" ] -> ReasoningSupport.Unsupported
        | _ when any [ "gemini-4-hydrogen"; "gemini-4-neon" ] && compatible "gemini" ->
            supported ("minimal" :: extended) "medium"
        | _ when starts "gemini-2.5-flash" && compatible "gemini" ->
            supported ("none" :: "minimal" :: standard) "medium"
        | _ when starts "gemini-3.8-flash" && compatible "gemini" -> supported standard "medium"
        | _ when starts "gemini-3" && name.Contains "flash" && compatible "gemini" ->
            supported ("minimal" :: standard) "medium"
        | _ when
            (starts "gemini-2.5-pro" || (starts "gemini-3" && name.Contains "pro"))
            && compatible "gemini"
            ->
            supported standard "medium"
        | _ when any [ "gemini-2.0"; "gemini-1.5"; "gemini-1.0" ] && compatible "gemini" -> ReasoningSupport.Unsupported
        | _ when any [ "deepseek-flash"; "deepseek-v4" ] && compatible "deepseek" ->
            supported ("none" :: lowHighMax) "high"
        | _ when any [ "deepseek-reasoner"; "deepseek-r1" ] && compatible "deepseek" -> supported lowHighMax "high"
        | _ when name = "deepseek-chat" && compatible "deepseek" -> ReasoningSupport.Unsupported
        | _ when any [ "qwen3.8"; "qwen4" ] && compatible "qwen" -> supported extended "xhigh"
        | _ when any [ "qwen3"; "qwen-plus"; "qwen-max"; "qwq" ] && compatible "qwen" -> supported optional "medium"
        | _ when starts "kimi-k3" && compatible "kimi" -> supported lowHighMax "max"
        | _ when any [ "kimi-k2.5"; "kimi-k2-thinking" ] && compatible "kimi" -> supported lowHighMax "high"
        | _ when any [ "glm-5.4"; "glm-5.3" ] && compatible "glm" -> supported lowHighMax "max"
        | _ when any [ "glm-4.5"; "glm-4.6"; "glm-4.7" ] && compatible "glm" -> supported ("none" :: lowHighMax) "high"
        | _ when any [ "grok-4.6"; "grok-4.7" ] && compatible "grok" -> supported extended "high"
        | _ when
            (starts "grok-4.5" || name = "grok-4" || name = "grok-4-0709")
            && compatible "grok"
            ->
            supported standard "high"
        | _ when starts "grok-4.3" && compatible "grok" -> supported [ "none"; "low"; "medium" ] "low"
        | _ when starts "grok-3-mini" && compatible "grok" -> supported [ "low"; "high" ] "low"
        | _ -> ReasoningSupport.Unknown

    let resolve liveLevels liveDefault kind endpoint (model: string) =
        let known () =
            knownSupport kind endpoint (model.Trim().ToLowerInvariant())

        match liveLevels with
        | None -> known ()
        | Some raw ->
            match sanitizeLevels raw with
            | [] -> ReasoningSupport.Unsupported
            | levels ->
                let preferred =
                    liveDefault
                    |> Option.orElseWith (fun () ->
                        match known () with
                        | ReasoningSupport.Supported(_, preferred) -> Some preferred
                        | _ -> None)

                match chooseDefault levels preferred with
                | Some level -> ReasoningSupport.Supported(levels, level)
                | None -> ReasoningSupport.Unsupported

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

    let bounded models =
        let valid limit value =
            not (String.IsNullOrWhiteSpace value || Seq.exists Char.IsControl value)
            && Encoding.UTF8.GetByteCount value <= limit

        let mutable usedBytes = 2

        models
        |> Seq.filter (fun model -> valid 256 model.slug && valid 512 model.display_name)
        |> Seq.distinctBy _.slug
        |> Seq.truncate 1000
        |> Seq.takeWhile (fun model ->
            // Reserve room for the IPC envelope using the escaped model payload size.
            usedBytes <- usedBytes + 1 + (JsonCodec.encodeToBytes codec model).Length
            usedBytes <= 768 * 1024)
        |> Seq.toList

    let matches (query: string) (slug: string) (name: string) =
        slug.Contains(query, StringComparison.OrdinalIgnoreCase)
        || name.Contains(query, StringComparison.OrdinalIgnoreCase)

    let reasoning (live: AvailableModel option) =
        ModelReasoning.resolve (live |> Option.bind _.reasoning_levels) (live |> Option.bind _.default_reasoning_level)
