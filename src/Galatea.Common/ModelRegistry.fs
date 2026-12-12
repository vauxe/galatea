namespace Galatea.App.Common

open System
open System.Globalization
open System.Text.RegularExpressions

[<RequireQualifiedAccess>]
type ReasoningSupport =
    | Supported of levels: string list * defaultLevel: string
    | Unsupported
    | Unknown

[<RequireQualifiedAccess>]
type internal RequestReasoning =
    | Effort of string option
    | ThinkingDisabled

[<RequireQualifiedAccess>]
type internal ImageInput =
    | Supported of detail: string
    | TextOnly

module internal ModelRegistry =
    let matches (query: string) (slug: string) (name: string) =
        slug.Contains(query, StringComparison.OrdinalIgnoreCase)
        || name.Contains(query, StringComparison.OrdinalIgnoreCase)

    type private Family =
        | OpenAi
        | Claude
        | Compatible of vendor: string

    type private InputLimit =
        | SharedWindow
        | Fixed of int64
        | Thinking of enabled: int64 * disabled: int64

    type private InputModality =
        | TextOnly
        | TextAndImages
        | TextAndOriginalImages

    type private ApiSupport =
        | Available
        | ChatWithoutTools
        | ChatToolsWithoutReasoning
        | ResponsesOnly
        | ResponsesWithoutTools

    type private ClaudeThinking =
        | NoAdaptiveThinking
        | AdaptiveThinking
        | BoundAdaptiveThinking

    type private Entry =
        {
            family: Family
            names: string list
            reasoning: ReasoningSupport
            apiWindow: int64 option
            subscription: (int64 * ReasoningSupport) option
            claudeThinking: ClaudeThinking
            maxInput: InputLimit
            input: InputModality
            api: ApiSupport
        }

    let private standard = [ "low"; "medium"; "high" ]
    let private extended = standard @ [ "xhigh" ]
    let private maximum = extended @ [ "max" ]
    let private ultra = maximum @ [ "ultra" ]
    let private publicMax = ReasoningSupport.Supported(maximum, "medium")

    let private publicOptionalMax =
        ReasoningSupport.Supported("none" :: maximum, "medium")

    let private lowHighMax = [ "low"; "high"; "max" ]

    let private supports levels preferred =
        ReasoningSupport.Supported(levels, preferred)

    let private unknown = ReasoningSupport.Unknown
    let private unsupported = ReasoningSupport.Unsupported
    let private thinkingSwitch = supports [ "default"; "none" ] "default"

    let private entry family input names reasoning apiWindow =
        {
            family = family
            names = names
            reasoning = reasoning
            apiWindow = apiWindow
            subscription = None
            claudeThinking = NoAdaptiveThinking
            maxInput = SharedWindow
            input = input
            api = Available
        }

    let private responsesOnly input names reasoning window =
        { entry OpenAi input names reasoning window with
            api = ResponsesOnly
        }

    // Subscription metadata imported from openai/codex at 010520de766c4f23f45a540b4c4d5c6c67fbf7ff.
    let private subscription levels preferred window = Some(window, supports levels preferred)

    let private longContext slug reasoning api subscription =
        { entry OpenAi TextAndOriginalImages [ slug ] reasoning (Some 1_050_000L) with
            maxInput = Fixed 922_000L
            api = api
            subscription = subscription
        }

    let private claude names reasoning window thinking =
        { entry Claude TextAndImages names reasoning window with
            claudeThinking = thinking
        }

    let private compat vendor input names reasoning window =
        entry (Compatible vendor) input names reasoning window

    let private gemini names levels preferred =
        compat "gemini" TextAndImages names (supports levels preferred) (Some 1_048_576L)

    let private qwenWithThinking input names reasoning =
        { compat "qwen" input names reasoning (Some 1_000_000L) with
            maxInput = Thinking(983_616L, 991_808L)
        }

    let private entries =
        [
            longContext "gpt-6.2-astra" publicMax ChatWithoutTools (subscription ultra "low" 272_000L)
            longContext "gpt-6.2-sol" publicMax ChatWithoutTools (subscription ultra "low" 272_000L)
            longContext "gpt-6-astra" publicMax ChatWithoutTools (subscription ultra "low" 272_000L)
            longContext "gpt-6.1-sol" publicMax ChatWithoutTools (subscription ultra "low" 272_000L)
            longContext "gpt-6.1-terra" publicOptionalMax ChatWithoutTools (subscription ultra "low" 500_000L)
            longContext "gpt-6-sol" publicOptionalMax ChatToolsWithoutReasoning (subscription ultra "medium" 272_000L)
            longContext
                "gpt-6-luna"
                publicOptionalMax
                ChatToolsWithoutReasoning
                (subscription maximum "medium" 272_000L)
            longContext "gpt-5.6-sol" publicOptionalMax Available None
            longContext "gpt-5.6-terra" publicOptionalMax Available None
            longContext "gpt-5.6-luna" publicOptionalMax Available (subscription maximum "medium" 272_000L)
            entry OpenAi TextAndOriginalImages [ "gpt-5.5" ] (supports ("none" :: extended) "medium") (Some 1_050_000L)
            entry OpenAi TextAndOriginalImages [ "gpt-5.4" ] (supports ("none" :: extended) "none") (Some 1_050_000L)
            responsesOnly
                TextAndImages
                [ "gpt-5.5-pro" ]
                (supports [ "medium"; "high"; "xhigh" ] "high")
                (Some 1_050_000L)
            responsesOnly
                TextAndImages
                [ "gpt-5.4-pro" ]
                (supports [ "medium"; "high"; "xhigh" ] "medium")
                (Some 1_050_000L)
            responsesOnly
                TextAndImages
                [ "gpt-5.2-pro" ]
                (supports [ "medium"; "high"; "xhigh" ] "medium")
                (Some 400_000L)
            entry
                OpenAi
                TextAndImages
                [ "gpt-5.2"; "gpt-5.4-mini" ]
                (supports ("none" :: extended) "none")
                (Some 400_000L)

            claude
                [ "claude-opus-5-5"; "claude-haiku-5-5" ]
                (supports maximum "medium")
                (Some 1_000_000L)
                BoundAdaptiveThinking
            claude
                [
                    "claude-sonnet-5-5"
                    "claude-fable-5-2"
                    "claude-fable-5-1"
                    "claude-mythos-5-2"
                    "claude-mythos-5-1"
                ]
                (supports maximum "high")
                (Some 1_000_000L)
                BoundAdaptiveThinking
            claude
                [
                    "claude-sonnet-5"
                    "claude-opus-5"
                    "claude-opus-4-8"
                    "claude-opus-4-7"
                    "claude-fable-5"
                    "claude-mythos-5"
                ]
                (supports maximum "high")
                (Some 1_000_000L)
                AdaptiveThinking
            claude
                [ "claude-opus-4-6"; "claude-sonnet-4-6" ]
                (supports (standard @ [ "max" ]) "high")
                (Some 1_000_000L)
                AdaptiveThinking
            claude [ "claude-haiku-4-5" ] unsupported (Some 200_000L) NoAdaptiveThinking

            gemini [ "gemini-4-hydrogen"; "gemini-4-neon" ] extended "high"
            gemini [ "gemini-4-carbon" ] standard "medium"
            gemini [ "gemini-3.8-flash" ] standard "medium"
            gemini [ "gemini-3.6-flash" ] ("minimal" :: standard) "medium"
            gemini [ "gemini-3.5-flash-lite"; "gemini-3.1-flash-lite" ] ("minimal" :: standard) "minimal"
            gemini [ "gemini-3.1-pro-preview" ] standard "high"
            gemini [ "gemini-3-flash-preview" ] ("minimal" :: standard) "high"
            gemini [ "gemini-2.5-flash-lite" ] ("none" :: "minimal" :: standard) "none"
            compat
                "deepseek"
                TextAndImages
                [ "deepseek-flash" ]
                (supports ("none" :: lowHighMax) "high")
                (Some 1_048_576L)
            compat "deepseek" TextOnly [ "deepseek-v4-pro" ] (supports ("none" :: lowHighMax) "high") (Some 1_048_576L)
            qwenWithThinking TextAndImages [ "qwen4-max" ] (supports [ "none"; "low"; "high"; "xhigh" ] "high")
            { qwenWithThinking TextAndImages [ "qwen4-35b-a3b" ] (supports [ "none"; "low"; "high"; "xhigh" ] "high") with
                // The model card publishes these two input limits to the nearest thousand.
                maxInput = Thinking(983_000L, 991_000L)
            }
            qwenWithThinking TextOnly [ "qwen3.7-max" ] thinkingSwitch
            qwenWithThinking TextAndImages [ "qwen3.7-plus"; "qwen3.7-flash"; "qwen3.6-plus" ] thinkingSwitch
            qwenWithThinking
                TextAndImages
                [
                    "qwen3.8-max"
                    "qwen3.8-flash"
                    "qwen3.8-27b"
                    "qwen3.8-omni-flash"
                    "qwen3.6-flash"
                ]
                (supports [ "none"; "low"; "medium"; "xhigh" ] "xhigh")
            qwenWithThinking TextOnly [ "qwen3.8-2.4t-a95b" ] (supports [ "none"; "low"; "medium"; "xhigh" ] "xhigh")
            { compat "qwen" TextAndImages [ "qwen3.6-35b-a3b" ] thinkingSwitch (Some 262_144L) with
                maxInput = Thinking(258_048L, 260_096L)
            }
            compat "qwen" TextAndImages [ "deepseek-v4.1-flash" ] (supports lowHighMax "high") (Some 1_000_000L)
            compat
                "kimi"
                TextAndImages
                [ "kimi-k3"; "kimi-k3.1-pro"; "kimi-k3.1-pro-highspeed" ]
                (supports lowHighMax "max")
                (Some 1_048_576L)
            compat
                "glm"
                TextAndImages
                [ "glm-5.4"; "glm-5.3-flash"; "glm-5.3-flashx"; "glm-5.3-flashx-legal" ]
                (supports lowHighMax "max")
                (Some 1_000_000L)
            compat "glm" TextOnly [ "glm-5.3" ] (supports lowHighMax "max") (Some 1_000_000L)
            compat "glm" TextOnly [ "glm-5.2" ] (supports [ "none"; "high"; "max" ] "max") (Some 1_000_000L)
            compat "glm" TextOnly [ "glm-5.1"; "glm-5"; "glm-5-turbo" ] unsupported (Some 200_000L)
            compat "glm" TextAndImages [ "glm-4.6v"; "glm-4.6v-flash"; "glm-4.6v-flashx" ] unsupported (Some 128_000L)
            compat "glm" TextAndImages [ "glm-4.5v" ] unsupported (Some 64_000L)
            compat
                "glm"
                TextOnly
                [ "glm-4.7"; "glm-4.7-flash"; "glm-4.7-flashx"; "glm-4.6" ]
                unsupported
                (Some 200_000L)
            compat "glm" TextOnly [ "glm-4.5" ] unsupported (Some 128_000L)
            compat
                "grok"
                TextAndImages
                [ "grok-4.5"; "grok-4.6"; "grok-4.7" ]
                (supports extended "high")
                (Some 500_000L)
            compat "grok" TextAndImages [ "grok-4.3" ] (supports ("none" :: extended) "low") (Some 1_000_000L)
            { compat
                  "grok"
                  TextAndImages
                  [ "grok-4.20-multi-agent-0309" ]
                  (supports extended "medium")
                  (Some 1_000_000L) with
                api = ResponsesWithoutTools
            }
            compat
                "grok"
                TextAndImages
                [ "grok-4.20-0309-reasoning"; "grok-4.20-0309-non-reasoning" ]
                unsupported
                (Some 1_000_000L)
        ]

    let private officialFamily (kind: ProviderKind) endpoint =
        match kind with
        | _ when ProviderKind.isDefaultEndpoint kind endpoint ->
            Some(if kind = ProviderKind.Anthropic then Claude else OpenAi)
        | ProviderKind.Anthropic when ProviderPresets.isDeepSeekMessages endpoint ->
            Some(Compatible ProviderPresets.deepSeek.name)
        | ProviderKind.OpenAi
        | ProviderKind.OpenAiCompat ->
            ProviderPresets.officialCompatibleAt (Some endpoint)
            |> Option.map (fun preset -> Compatible preset.name)
        | _ -> None

    let private snapshotSuffix = Regex("-[0-9]{4}(?:-[0-9]{2}-[0-9]{2}|[0-9]{4})\\z")
    let private snapshotDateFormats = [| "yyyy-MM-dd"; "yyyyMMdd" |]

    let private normalizedModel (model: string) =
        let rec unqualify (slug: string) =
            match slug.Split('/', 2) with
            | [| ("models" | "openai" | "anthropic" | "google" | "deepseek" | "qwen" | "moonshotai" | "z-ai" | "x-ai")
                 name |] -> unqualify name
            | _ -> slug

        let slug = unqualify (model.Trim().ToLowerInvariant())

        snapshotSuffix.Replace(
            slug,
            fun suffix ->
                match
                    DateOnly.TryParseExact(
                        suffix.Value.AsSpan(1),
                        snapshotDateFormats,
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.None
                    )
                with
                | true, _ -> ""
                | false, _ -> suffix.Value
        )

    let private findEntry kind family (slug: string) =
        let allows row =
            match family with
            | Some vendor -> row.family = vendor
            | None ->
                match kind, row.family with
                | ProviderKind.OpenAiCompat, _ -> true
                | ProviderKind.Anthropic, Claude -> true
                | (ProviderKind.OpenAi | ProviderKind.ChatGpt), OpenAi -> true
                | _ -> false

        if slug.EndsWith("-latest", StringComparison.Ordinal) then
            None
        else
            entries
            |> List.tryFind (fun row ->
                List.contains slug row.names
                && allows row
                && (kind <> ProviderKind.ChatGpt || row.subscription.IsSome))

    let private reasoningFor kind official row =
        match kind, row.reasoning with
        | ProviderKind.ChatGpt, _ -> row.subscription |> Option.map snd |> Option.defaultValue unknown
        | _, support when support = thinkingSwitch && (kind <> ProviderKind.OpenAiCompat || not official) -> unknown
        | _, support -> support

    let reasoning kind endpoint model =
        let family = endpoint |> Option.bind (officialFamily kind)

        findEntry kind family (normalizedModel model)
        |> Option.map (reasoningFor kind family.IsSome)
        |> Option.defaultValue unknown

    let private officialEntry kind endpoint model =
        officialFamily kind endpoint
        |> Option.bind (fun family -> findEntry kind (Some family) (normalizedModel model))

    let window kind endpoint model =
        officialEntry kind endpoint model
        |> Option.bind (fun row ->
            if kind = ProviderKind.ChatGpt then
                row.subscription |> Option.map fst
            else
                row.apiWindow)

    let maxInput kind endpoint model effort =
        match officialEntry kind endpoint model |> Option.map _.maxInput with
        | _ when kind = ProviderKind.ChatGpt -> None
        | Some(Fixed tokens) -> Some tokens
        | Some(Thinking(enabled, disabled)) -> Some(if effort = Some "none" then disabled else enabled)
        | _ -> None

    let private acceptedEfforts kind slug row =
        match row.family, row.reasoning with
        | _, _ when kind = ProviderKind.ChatGpt || row.reasoning = thinkingSwitch -> None
        | _, ReasoningSupport.Unsupported -> Some []
        | family, ReasoningSupport.Supported(levels, _) ->
            match family with
            | Compatible "glm" when slug = "glm-5.2" -> Some("none" :: "minimal" :: maximum)
            | Compatible "deepseek" -> Some("none" :: "minimal" :: ultra)
            | Compatible "gemini" when
                kind = ProviderKind.OpenAiCompat
                && slug.StartsWith("gemini-4-", StringComparison.Ordinal)
                ->
                Some("minimal" :: levels)
            | Compatible "qwen" when slug = "deepseek-v4.1-flash" -> Some("minimal" :: ultra)
            | Compatible "qwen" -> Some("none" :: "minimal" :: maximum)
            | OpenAi
            | Claude
            | Compatible("gemini" | "grok" | "kimi" | "glm") -> Some levels
            | _ -> None
        | _ -> None

    let private imageInput entry advertised =
        match advertised, entry with
        | Some false, _ -> ImageInput.TextOnly
        | _, Some { input = TextAndOriginalImages } -> ImageInput.Supported "original"
        | _, Some { input = TextAndImages }
        | Some true, _
        | None, None -> ImageInput.Supported "high"
        | None, Some _ -> ImageInput.TextOnly

    let bindRequest kind endpoint (model: string) effort hasTools =
        let slug = normalizedModel model

        let entry =
            officialFamily kind endpoint
            |> Option.bind (fun family -> findEntry kind (Some family) slug)

        let resolve liveLevels liveImages =
            let requested =
                let switchesThinking =
                    entry |> Option.exists (fun row -> reasoningFor kind true row = thinkingSwitch)

                match effort, liveLevels with
                | None, _ -> Ok(RequestReasoning.Effort None)
                // The boolean switch can disable thinking even without effort tiers.
                | Some "none", (None | Some []) when switchesThinking -> Ok RequestReasoning.ThinkingDisabled
                | Some _, (None | Some []) when switchesThinking ->
                    Error $"%s{model} supports only disabling thinking on this endpoint."
                | Some level, _ ->
                    match
                        liveLevels
                        |> Option.orElseWith (fun () -> entry |> Option.bind (acceptedEfforts kind slug))
                    with
                    | Some [] -> Error $"%s{model} does not support reasoning_effort on this endpoint."
                    | Some values when not (List.contains level values) ->
                        let choices = String.concat ", " values
                        Error $"%s{model} supports reasoning effort %s{choices} on this endpoint."
                    | _ -> Ok(RequestReasoning.Effort effort)

            requested
            |> Result.map (fun reasoning -> imageInput entry liveImages, reasoning)

        match entry with
        | Some { api = ResponsesOnly } when kind = ProviderKind.OpenAiCompat ->
            Error $"%s{model} requires the OpenAI Responses API. Select provider kind openai."
        | Some { api = ResponsesWithoutTools } when kind = ProviderKind.OpenAiCompat ->
            Error $"%s{model} requires the Grok Responses API. Select provider kind openai with this endpoint."
        | Some { api = ResponsesWithoutTools } when hasTools ->
            Error $"%s{model} does not support client tool calling on this endpoint."
        | Some row when
            kind = ProviderKind.OpenAiCompat
            && hasTools
            && (row.api = ChatWithoutTools
                || (row.api = ChatToolsWithoutReasoning && effort <> Some "none"))
            ->
            Error
                $"Tool calling with %s{model} requires the OpenAI Responses API at this reasoning effort. Select provider kind openai."
        | _ -> Ok resolve

    let validateBinding kind endpoint model =
        bindRequest kind endpoint model None false |> Result.map ignore

    let private claudeThinking model =
        findEntry ProviderKind.Anthropic (Some Claude) (normalizedModel model)
        |> Option.map _.claudeThinking

    let bindsThinking model =
        claudeThinking model = Some BoundAdaptiveThinking

    let supportsAdaptiveThinking model =
        claudeThinking model |> Option.exists ((<>) NoAdaptiveThinking)

module ModelWindows =
    let fallback = 128_000L
    let defaultOutput = 8_192L

    let officialDefault kind endpoint model =
        ModelRegistry.window kind endpoint model |> Option.defaultValue fallback
