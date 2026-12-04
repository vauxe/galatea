namespace Galatea.App.Common

open System
open System.Globalization

module ModelWindows =
    let fallback = 128_000L
    let defaultOutput = 8_192L

    let private flagship =
        set
            [
                "gpt-6.2-astra"
                "gpt-6.2-sol"
                "gpt-6-astra"
                "gpt-6.1-sol"
                "gpt-6-sol"
                "gpt-6-luna"
                "gpt-5.5"
                "gpt-5.4"
            ]

    let private undated (format: string) (slug: string) =
        let dash = slug.Length - format.Length - 1

        if
            dash > 0
            && slug[dash] = '-'
            && fst (
                DateOnly.TryParseExact(
                    slug.Substring(dash + 1),
                    format,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None
                )
            )
        then
            slug.Substring(0, dash)
        else
            slug

    let officialDefault (kind: ProviderKind) endpoint (slug: string) =
        let starts (prefix: string) =
            slug.StartsWith(prefix, StringComparison.Ordinal)

        let any prefixes = List.exists starts prefixes
        let official = ProviderKind.matchesOfficialEndpoint endpoint

        match kind with
        | ProviderKind.ChatGpt when official kind.defaultBaseUrl ->
            match slug with
            | "gpt-6.1-terra" -> 500_000L
            | "gpt-daybreak-red-latest" -> 372_000L
            | "gpt-5.6-sol"
            | "gpt-5.6-terra"
            | "gpt-5.6-luna"
            | "gpt-daybreak-blue-latest"
            | "codex-auto-review" -> 272_000L
            | _ when flagship.Contains slug -> 272_000L
            | _ -> fallback
        | ProviderKind.OpenAi when official kind.defaultBaseUrl ->
            let model = undated "yyyy-MM-dd" slug

            match model with
            | "gpt-6.1-terra"
            | "gpt-5.6-sol"
            | "gpt-5.6-terra"
            | "gpt-5.6-luna"
            | "gpt-5.4-pro" -> 1_050_000L
            | _ when flagship.Contains model -> 1_050_000L
            | "gpt-5.4-nano"
            | "gpt-5.4-mini"
            | "gpt-5.3"
            | "gpt-5.3-codex"
            | "gpt-5.2"
            | "gpt-5.2-pro"
            | "gpt-5.2-codex"
            | "gpt-5.1"
            | "gpt-5.1-codex"
            | "gpt-5.1-codex-mini"
            | "gpt-5.1-codex-max"
            | "gpt-5-mini"
            | "gpt-5-nano"
            | "gpt-5-pro"
            | "gpt-5" -> 400_000L
            | "gpt-4.1"
            | "gpt-4.1-mini"
            | "gpt-4.1-nano" -> 1_047_576L
            | "o4-mini"
            | "o4-mini-deep-research"
            | "o3"
            | "o3-mini"
            | "o3-pro"
            | "o3-deep-research"
            | "o1"
            | "o1-pro" -> 200_000L
            | _ -> fallback
        | ProviderKind.Anthropic when official kind.defaultBaseUrl || official (kind.defaultBaseUrl + "/v1") ->
            match undated "yyyyMMdd" slug with
            | "claude-opus-5-5"
            | "claude-sonnet-5-5"
            | "claude-haiku-5-5"
            | "claude-opus-4-7"
            | "claude-opus-4-6"
            | "claude-sonnet-4-6" -> 1_000_000L
            | "claude-haiku-4-5"
            | "claude-sonnet-4-5"
            | "claude-opus-4-5"
            | "claude-opus-4-1"
            | "claude-opus-4"
            | "claude-sonnet-4"
            | "claude-3-7-sonnet"
            | "claude-3-5-sonnet"
            | "claude-3-5-haiku"
            | "claude-3-sonnet"
            | "claude-3-opus"
            | "claude-3-haiku" -> 200_000L
            | _ -> fallback
        | ProviderKind.OpenAiCompat ->
            match ProviderPresets.officialCompatibleAt (Some endpoint) |> Option.map _.name with
            | Some "gemini" when
                any
                    [
                        "gemini-4-hydrogen"
                        "gemini-4-neon"
                        "gemini-3"
                        "gemini-2.5-"
                        "gemini-2.0-"
                        "gemini-1.5-"
                    ]
                ->
                1_048_576L
            | Some "deepseek" when any [ "deepseek-flash"; "deepseek-v4" ] -> 1_048_576L
            | Some "deepseek" when slug = "deepseek-chat" || any [ "deepseek-reasoner"; "deepseek-r1" ] -> 131_072L
            | Some "qwen" when
                slug = "qwen-plus-2025-12-01"
                || any [ "qwen4"; "qwen3.8"; "qwen3.7"; "qwen3.6"; "qwen3.5" ]
                ->
                1_048_576L
            | Some "qwen" when slug = "qwen-plus" || slug = "qwen-max" || any [ "qwen3"; "qwq" ] -> 131_072L
            | Some "kimi" when starts "kimi-k3" -> 1_000_000L
            | Some "kimi" when starts "kimi-k2" -> 262_144L
            | Some "glm" when starts "glm-5" -> 1_000_000L
            | Some "glm" when any [ "glm-4.7"; "glm-4.6" ] -> 200_000L
            | Some "grok" when any [ "grok-4.7"; "grok-4.6"; "grok-4.5" ] -> 500_000L
            | Some "grok" when any [ "grok-4.3"; "grok-4.20" ] -> 1_000_000L
            | Some "grok" when slug = "grok-4" || starts "grok-4-" -> 256_000L
            | Some "grok" when starts "grok-3" -> 131_072L
            | _ -> fallback
        | _ -> fallback
