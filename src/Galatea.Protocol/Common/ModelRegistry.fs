namespace Galatea.App.Common

open System
open System.Globalization

[<RequireQualifiedAccess>]
type ReasoningSupport =
    | Supported of levels: string list * defaultLevel: string
    | Unsupported
    | Unknown

module internal ModelRegistry =
    type private Selector =
        | Exact of string list
        | Prefix of string list
        | Dated of format: string * names: string list
        | PrefixContaining of prefix: string * fragment: string
        | ClaudeAdaptive

    type private Family =
        | OpenAi
        | Claude
        | Compatible of vendor: string

    type private CatalogModel =
        {
            slug: string
            acceptsImages: bool
            originalImageDetail: bool
        }

    type private Entry =
        {
            family: Family
            names: Selector
            reasoning: ReasoningSupport
            apiWindow: int64 option
            subscriptionWindow: int64 option
            adaptiveThinking: bool
            catalog: CatalogModel option
        }

    let private standard = [ "low"; "medium"; "high" ]
    let private optional = "none" :: standard
    let private extended = standard @ [ "xhigh" ]
    let private maximum = extended @ [ "max" ]
    let private ultra = maximum @ [ "ultra" ]
    let private lowHighMax = [ "low"; "high"; "max" ]

    let private supports levels preferred =
        ReasoningSupport.Supported(levels, preferred)

    let private unknown = ReasoningSupport.Unknown
    let private unsupported = ReasoningSupport.Unsupported
    let private iso names = Dated("yyyy-MM-dd", names)
    let private compact names = Dated("yyyyMMdd", names)

    let private entry family names reasoning apiWindow =
        {
            family = family
            names = names
            reasoning = reasoning
            apiWindow = apiWindow
            subscriptionWindow = None
            adaptiveThinking = false
            catalog = None
        }

    // Model metadata imported from openai/codex at 010520de766c4f23f45a540b4c4d5c6c67fbf7ff.
    let private catalog slug levels preferred apiWindow subscriptionWindow =
        { entry OpenAi (iso [ slug ]) (supports levels preferred) apiWindow with
            subscriptionWindow = Some subscriptionWindow
            catalog =
                Some
                    {
                        slug = slug
                        acceptsImages = true
                        originalImageDetail = true
                    }
        }

    let private claude names reasoning window adaptive =
        { entry Claude names reasoning window with
            adaptiveThinking = adaptive
        }

    let private compat vendor names reasoning window =
        entry (Compatible vendor) names reasoning window

    // Earlier matching rows supply more specific capabilities. Unknown properties fall through.
    let private entries =
        [
            catalog "gpt-6.2-astra" ultra "low" (Some 1_050_000L) 272_000L
            catalog "gpt-6.2-sol" ultra "low" (Some 1_050_000L) 272_000L
            catalog "gpt-6-astra" ultra "low" (Some 1_050_000L) 272_000L
            catalog "gpt-6.1-sol" ultra "low" (Some 1_050_000L) 272_000L
            catalog "gpt-6.1-terra" ultra "low" (Some 1_050_000L) 500_000L
            catalog "gpt-6-sol" ultra "medium" (Some 1_050_000L) 272_000L
            catalog "gpt-6-luna" maximum "medium" (Some 1_050_000L) 272_000L
            catalog "gpt-5.6-sol" ultra "low" (Some 1_050_000L) 272_000L
            catalog "gpt-5.6-terra" ultra "medium" (Some 1_050_000L) 272_000L
            catalog "gpt-5.6-luna" maximum "medium" (Some 1_050_000L) 272_000L
            catalog "gpt-daybreak-blue-latest" ultra "low" None 272_000L
            catalog "gpt-daybreak-red-latest" ultra "medium" None 372_000L
            catalog "gpt-5.5" extended "medium" (Some 1_050_000L) 272_000L
            catalog "gpt-5.4" ("none" :: extended) "medium" (Some 1_050_000L) 272_000L
            catalog "codex-auto-review" maximum "medium" None 272_000L
            entry OpenAi (iso [ "gpt-5.4-pro" ]) (supports [ "medium"; "high"; "xhigh" ] "medium") (Some 1_050_000L)
            entry OpenAi (iso [ "gpt-5.2-pro" ]) (supports [ "medium"; "high"; "xhigh" ] "medium") (Some 400_000L)
            entry OpenAi (iso [ "gpt-5-pro" ]) (supports [ "high" ] "high") (Some 400_000L)
            entry OpenAi (iso [ "gpt-5.2" ]) (supports ("none" :: extended) "medium") (Some 400_000L)
            entry OpenAi (iso [ "gpt-5.2-codex"; "gpt-5.3-codex" ]) (supports extended "medium") (Some 400_000L)
            entry
                OpenAi
                (Prefix [ "gpt-5.2-codex"; "gpt-5.3-codex"; "gpt-5.4-codex" ])
                (supports extended "medium")
                None
            entry OpenAi (iso [ "gpt-5.3-pro" ]) (supports extended "medium") None
            entry
                OpenAi
                (iso [ "gpt-5"; "gpt-5-mini"; "gpt-5-nano" ])
                (supports ("minimal" :: standard) "medium")
                (Some 400_000L)
            entry
                OpenAi
                (Prefix [ "gpt-5-mini"; "gpt-5-nano"; "gpt-5-2025" ])
                (supports ("minimal" :: standard) "medium")
                None
            entry OpenAi (iso [ "gpt-5.4-nano"; "gpt-5.4-mini"; "gpt-5.3" ]) unknown (Some 400_000L)
            entry
                OpenAi
                (iso [ "gpt-5.1"; "gpt-5.1-codex"; "gpt-5.1-codex-mini"; "gpt-5.1-codex-max" ])
                (supports optional "medium")
                (Some 400_000L)
            entry OpenAi (Prefix [ "gpt-5.1" ]) (supports optional "medium") None
            entry OpenAi (iso [ "gpt-4.1"; "gpt-4.1-mini"; "gpt-4.1-nano" ]) unsupported (Some 1_047_576L)
            entry OpenAi (Prefix [ "gpt-4"; "gpt-3.5" ]) unsupported None
            entry
                OpenAi
                (iso
                    [
                        "o1"
                        "o1-pro"
                        "o3"
                        "o3-mini"
                        "o3-pro"
                        "o3-deep-research"
                        "o4-mini"
                        "o4-mini-deep-research"
                    ])
                (supports standard "medium")
                (Some 200_000L)
            entry OpenAi (Prefix [ "o1-"; "o3-"; "o4-mini" ]) (supports standard "medium") None

            claude
                (compact [ "claude-opus-5-5"; "claude-haiku-5-5" ])
                (supports maximum "medium")
                (Some 1_000_000L)
                true
            claude (compact [ "claude-sonnet-5-5"; "claude-opus-4-7" ]) (supports maximum "high") (Some 1_000_000L) true
            claude (compact [ "claude-opus-4-6" ]) (supports (standard @ [ "max" ]) "high") (Some 1_000_000L) true
            claude (compact [ "claude-sonnet-4-6" ]) (supports standard "high") (Some 1_000_000L) true
            claude (compact [ "claude-opus-4-5" ]) (supports standard "high") (Some 200_000L) false
            claude
                (compact
                    [
                        "claude-haiku-4-5"
                        "claude-sonnet-4-5"
                        "claude-3-7-sonnet"
                        "claude-3-5-sonnet"
                        "claude-3-5-haiku"
                        "claude-3-sonnet"
                        "claude-3-opus"
                        "claude-3-haiku"
                    ])
                unsupported
                (Some 200_000L)
                false
            claude (compact [ "claude-opus-4-1"; "claude-opus-4"; "claude-sonnet-4" ]) unknown (Some 200_000L) false
            claude (Prefix [ "claude-opus-5-5"; "claude-haiku-5-5" ]) (supports maximum "medium") None false
            claude (Prefix [ "claude-sonnet-5-5"; "claude-opus-4-7" ]) (supports maximum "high") None false
            claude (Prefix [ "claude-opus-4-6" ]) (supports (standard @ [ "max" ]) "high") None false
            claude (Prefix [ "claude-sonnet-4-6"; "claude-opus-4-5" ]) (supports standard "high") None false
            claude (Prefix [ "claude-haiku-4-5"; "claude-sonnet-4-5"; "claude-3-" ]) unsupported None false
            claude ClaudeAdaptive unknown None true

            compat
                "gemini"
                (Prefix [ "gemini-4-hydrogen"; "gemini-4-neon" ])
                (supports ("minimal" :: extended) "medium")
                (Some 1_048_576L)
            compat
                "gemini"
                (Prefix [ "gemini-2.5-flash" ])
                (supports ("none" :: "minimal" :: standard) "medium")
                (Some 1_048_576L)
            compat "gemini" (Prefix [ "gemini-3.8-flash" ]) (supports standard "medium") (Some 1_048_576L)
            compat
                "gemini"
                (PrefixContaining("gemini-3", "flash"))
                (supports ("minimal" :: standard) "medium")
                (Some 1_048_576L)
            compat "gemini" (PrefixContaining("gemini-3", "pro")) (supports standard "medium") (Some 1_048_576L)
            compat "gemini" (Prefix [ "gemini-2.5-pro" ]) (supports standard "medium") (Some 1_048_576L)
            compat "gemini" (Prefix [ "gemini-3"; "gemini-2.5-" ]) unknown (Some 1_048_576L)
            compat "gemini" (Prefix [ "gemini-2.0"; "gemini-1.5" ]) unsupported (Some 1_048_576L)
            compat "gemini" (Prefix [ "gemini-1.0" ]) unsupported None
            compat
                "deepseek"
                (Prefix [ "deepseek-flash"; "deepseek-v4" ])
                (supports ("none" :: lowHighMax) "high")
                (Some 1_048_576L)
            compat
                "deepseek"
                (Prefix [ "deepseek-reasoner"; "deepseek-r1" ])
                (supports lowHighMax "high")
                (Some 131_072L)
            compat "deepseek" (Exact [ "deepseek-chat" ]) unsupported (Some 131_072L)
            compat "qwen" (Prefix [ "qwen3.8"; "qwen4" ]) (supports extended "xhigh") (Some 1_048_576L)
            compat "qwen" (Prefix [ "qwen3.7"; "qwen3.6"; "qwen3.5" ]) (supports optional "medium") (Some 1_048_576L)
            compat "qwen" (Exact [ "qwen-plus-2025-12-01" ]) (supports optional "medium") (Some 1_048_576L)
            compat "qwen" (Exact [ "qwen-plus"; "qwen-max" ]) (supports optional "medium") (Some 131_072L)
            compat "qwen" (Prefix [ "qwen3"; "qwq" ]) (supports optional "medium") (Some 131_072L)
            compat "qwen" (Prefix [ "qwen-plus"; "qwen-max" ]) (supports optional "medium") None
            compat "kimi" (Prefix [ "kimi-k3" ]) (supports lowHighMax "max") (Some 1_000_000L)
            compat "kimi" (Prefix [ "kimi-k2.5"; "kimi-k2-thinking" ]) (supports lowHighMax "high") (Some 262_144L)
            compat "kimi" (Prefix [ "kimi-k2" ]) unknown (Some 262_144L)
            compat "glm" (Prefix [ "glm-5.4"; "glm-5.3" ]) (supports lowHighMax "max") (Some 1_000_000L)
            compat "glm" (Prefix [ "glm-5" ]) unknown (Some 1_000_000L)
            compat "glm" (Prefix [ "glm-4.7"; "glm-4.6" ]) (supports ("none" :: lowHighMax) "high") (Some 200_000L)
            compat "glm" (Prefix [ "glm-4.5" ]) (supports ("none" :: lowHighMax) "high") (Some 128_000L)
            compat "grok" (Prefix [ "grok-4.6"; "grok-4.7" ]) (supports extended "high") (Some 500_000L)
            compat "grok" (Prefix [ "grok-4.5" ]) (supports standard "high") (Some 500_000L)
            compat "grok" (Prefix [ "grok-4.3" ]) (supports [ "none"; "low"; "medium" ] "low") (Some 1_000_000L)
            compat "grok" (Prefix [ "grok-4.20-multi-agent" ]) (supports extended "medium") (Some 1_000_000L)
            compat "grok" (Prefix [ "grok-4.20" ]) unsupported (Some 1_000_000L)
            compat "grok" (Exact [ "grok-4"; "grok-4-0709" ]) (supports standard "high") (Some 256_000L)
            compat "grok" (Prefix [ "grok-4-" ]) unknown (Some 256_000L)
            compat "grok" (Prefix [ "grok-3-mini" ]) (supports [ "low"; "high" ] "low") (Some 131_072L)
            compat "grok" (Prefix [ "grok-3" ]) unknown (Some 131_072L)
        ]

    let private adaptive (slug: string) =
        let dated =
            function
            | [] -> true
            | [ date: string ] -> date.Length = 8 && Seq.forall Char.IsAsciiDigit date
            | _ -> false

        match slug.Split('-') |> Array.toList with
        | "claude" :: "fable" :: version :: _ -> version <> ""
        | "claude" :: family :: "4" :: ("6" | "7" | "8") :: suffix -> family <> "" && dated suffix
        | "claude" :: ("opus" | "sonnet") :: "5" :: suffix when dated suffix -> true
        | "claude" :: family :: "5" :: minor :: suffix ->
            family <> ""
            && minor <> ""
            && Seq.forall Char.IsAsciiDigit minor
            && dated suffix
        | _ -> false

    let private matches (slug: string) =
        let starts (prefix: string) =
            slug.StartsWith(prefix, StringComparison.Ordinal)

        function
        | Exact names -> List.contains slug names
        | Prefix names -> List.exists starts names
        | PrefixContaining(prefix, fragment) -> starts prefix && slug.Contains(fragment, StringComparison.Ordinal)
        | Dated(format, names) ->
            List.contains slug names
            || (let dash = slug.Length - format.Length - 1

                dash > 0
                && slug[dash] = '-'
                && List.contains (slug.Substring(0, dash)) names
                && fst (
                    DateOnly.TryParseExact(
                        slug.Substring(dash + 1),
                        format,
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.None
                    )
                ))
        | ClaudeAdaptive -> adaptive slug

    let private normalizedModel (model: string) =
        let slug = model.Trim().ToLowerInvariant()

        match slug.Split('/', 2) with
        | [| ("openai" | "anthropic" | "google" | "deepseek" | "qwen" | "moonshotai" | "z-ai" | "x-ai"); name |] -> name
        | _ -> slug

    let reasoning kind endpoint model =
        let slug = normalizedModel model
        let preset = ProviderPresets.savedCompatible "" endpoint |> Option.map _.name

        let allowed =
            function
            | OpenAi -> kind <> ProviderKind.Anthropic
            | Claude -> kind = ProviderKind.Anthropic || kind = ProviderKind.OpenAiCompat
            | Compatible vendor -> kind = ProviderKind.OpenAiCompat && Option.forall ((=) vendor) preset

        entries
        |> List.tryPick (fun row ->
            if row.reasoning <> unknown && allowed row.family && matches slug row.names then
                Some row.reasoning
            else
                None)
        |> Option.defaultValue unknown

    let window (kind: ProviderKind) endpoint model =
        let slug = normalizedModel model
        let official = ProviderKind.matchesOfficialEndpoint endpoint

        let preset =
            ProviderPresets.officialCompatibleAt (Some endpoint) |> Option.map _.name

        let lookup row =
            match row.family, kind with
            | OpenAi, ProviderKind.ChatGpt when official kind.defaultBaseUrl ->
                if row.catalog |> Option.exists (fun item -> item.slug = slug) then
                    row.subscriptionWindow
                else
                    None
            | OpenAi, ProviderKind.OpenAi when official kind.defaultBaseUrl -> row.apiWindow
            | Claude, ProviderKind.Anthropic when official kind.defaultBaseUrl || official (kind.defaultBaseUrl + "/v1") ->
                row.apiWindow
            | Compatible vendor, ProviderKind.OpenAiCompat when preset = Some vendor -> row.apiWindow
            | _ -> None

        entries
        |> List.tryPick (fun row -> if matches slug row.names then lookup row else None)

    let supportsAdaptiveThinking model =
        let slug = normalizedModel model

        entries
        |> List.exists (fun row -> row.adaptiveThinking && matches slug row.names)

    let imageDetail (kind: ProviderKind) endpoint slug =
        let catalog =
            if kind <> ProviderKind.Anthropic && endpoint = kind.defaultBaseUrl then
                entries
                |> List.tryPick (fun row -> row.catalog |> Option.filter (fun model -> model.slug = slug))
            else
                None

        match catalog with
        | Some { acceptsImages = false } -> None
        | Some { originalImageDetail = true } -> Some "original"
        | _ -> Some "high"

module ModelWindows =
    let fallback = 128_000L
    let defaultOutput = 8_192L

    let officialDefault kind endpoint model =
        ModelRegistry.window kind endpoint model |> Option.defaultValue fallback
