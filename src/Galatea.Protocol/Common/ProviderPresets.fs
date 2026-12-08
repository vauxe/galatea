namespace Galatea.App.Common

open System

type ProviderPreset =
    {
        name: string
        label: string
        kind: ProviderKind
        keyEnvironment: string option
        baseUrl: string option
        model: string option
    }

module ProviderPresets =
    let unusedName name existing =
        let rec available candidate suffix =
            if Map.containsKey candidate existing then
                available $"{name}-{suffix}" (suffix + 1)
            else
                candidate

        available name 2

    let private standard (kind: ProviderKind) label environment model =
        {
            name = kind.key
            label = label
            kind = kind
            keyEnvironment = environment
            baseUrl = None
            model = model
        }

    let anthropic =
        standard ProviderKind.Anthropic "Anthropic" (Some "ANTHROPIC_API_KEY") (Some "claude-opus-5-5")

    let openAi =
        standard ProviderKind.OpenAi "OpenAI" (Some "OPENAI_API_KEY") (Some "gpt-6.2-astra")

    let compatible = standard ProviderKind.OpenAiCompat "OpenAI-Compatible" None None

    let chatGpt = standard ProviderKind.ChatGpt "ChatGPT" None (Some "gpt-6.2-astra")

    let private compatiblePreset name label endpoint environment model =
        {
            name = name
            label = label
            kind = ProviderKind.OpenAiCompat
            baseUrl = Some endpoint
            keyEnvironment = Some environment
            model = Some model
        }

    let deepSeek =
        compatiblePreset "deepseek" "DeepSeek" "https://api.deepseek.com/v1" "DEEPSEEK_API_KEY" "deepseek-flash"

    let internal deepSeekMessagesBase = "https://api.deepseek.com/anthropic"

    let internal isDeepSeekMessages endpoint =
        let matches = ProviderKind.matchesOfficialEndpoint endpoint
        matches deepSeekMessagesBase || matches (deepSeekMessagesBase + "/v1")

    let gemini =
        compatiblePreset
            "gemini"
            "Gemini"
            "https://generativelanguage.googleapis.com/v1beta/openai"
            "GEMINI_API_KEY"
            "gemini-3.8-flash"

    let qwen =
        compatiblePreset
            "qwen"
            "Qwen"
            "https://dashscope.aliyuncs.com/compatible-mode/v1"
            "DASHSCOPE_API_KEY"
            "qwen3.7-plus"

    let kimi =
        compatiblePreset "kimi" "Kimi" "https://api.moonshot.cn/v1" "MOONSHOT_API_KEY" "kimi-k3.1-pro"

    let glm =
        compatiblePreset "glm" "GLM" "https://open.bigmodel.cn/api/paas/v4" "ZHIPU_API_KEY" "glm-5.4"

    let grok =
        compatiblePreset "grok" "Grok" "https://api.x.ai/v1" "XAI_API_KEY" "grok-4.7"

    let all =
        [
            anthropic
            chatGpt
            deepSeek
            gemini
            glm
            grok
            kimi
            openAi
            qwen
            compatible
        ]

    let private officialCompatible =
        all
        |> List.filter (fun preset -> preset.kind = ProviderKind.OpenAiCompat && preset.baseUrl.IsSome)

    let internationalEndpoint preset =
        if preset = qwen then
            Some "https://dashscope-intl.aliyuncs.com/compatible-mode/v1"
        elif preset = kimi then
            Some "https://api.moonshot.ai/v1"
        elif preset = glm then
            Some "https://api.z.ai/api/paas/v4"
        else
            None

    let private qwenWorkspace (endpoint: string) =
        match Uri.TryCreate(endpoint, UriKind.Absolute) with
        | true, NonNull uri when
            uri.Scheme = "https"
            && uri.IsDefaultPort
            && uri.UserInfo = ""
            && uri.Query = ""
            && uri.Fragment = ""
            && uri.AbsolutePath.TrimEnd('/') = "/compatible-mode/v1"
            ->
            match uri.Host.Split('.') with
            | [| workspace
                 ("cn-beijing" | "ap-southeast-1" | "us-east-1" | "eu-central-1" | "ap-northeast-1" | "cn-hongkong")
                 "maas"
                 "aliyuncs"
                 "com" |] -> workspace.Length > 0
            | _ -> false
        | _ -> false

    let officialCompatibleAt (endpoint: string option) =
        endpoint
        |> Option.bind (fun url ->
            let matches = ProviderKind.matchesOfficialEndpoint url

            officialCompatible
            |> List.tryFind (fun preset ->
                Option.exists matches preset.baseUrl
                || Option.exists matches (internationalEndpoint preset)
                || (preset = qwen
                    && (matches "https://dashscope-us.aliyuncs.com/compatible-mode/v1"
                        || matches "https://cn-hongkong.dashscope.aliyuncs.com/compatible-mode/v1"
                        || qwenWorkspace url))
                || (preset = deepSeek && matches "https://api.deepseek.com")))

    let savedCompatible name endpoint =
        officialCompatibleAt endpoint
        |> Option.orElseWith (fun () ->
            officialCompatible
            |> List.tryFind (fun preset -> String.Equals(name, preset.name, StringComparison.OrdinalIgnoreCase)))

    let private characterId preset =
        match preset.kind with
        | ProviderKind.Anthropic -> "claude"
        | ProviderKind.OpenAi
        | ProviderKind.ChatGpt -> "gpt"
        | ProviderKind.OpenAiCompat -> preset.name

    let forCharacter id =
        anthropic :: chatGpt :: officialCompatible
        |> List.tryFind (fun preset -> characterId preset = id)

    let pairingLabel id =
        match forCharacter id with
        | Some preset when preset = chatGpt -> openAi.label + " / " + chatGpt.label
        | preset -> (defaultArg preset compatible).label

    let characterForKindAndEndpoint kind name endpoint =
        match kind with
        | ProviderKind.Anthropic -> Some(characterId anthropic)
        | ProviderKind.OpenAi
        | ProviderKind.ChatGpt -> Some(characterId chatGpt)
        | ProviderKind.OpenAiCompat -> savedCompatible name endpoint |> Option.map characterId

namespace Galatea.Protocol

open Galatea.App.Common

type ModelDto =
    {
        provider: string
        model: string
        max_tokens: int64 option
        context_window: int64 option
        reasoning_effort: string option
        reasoning_summary: ReasoningSummary option
    }

module internal ModelDto =
    let select provider model effort previous =
        let existing = previous |> Option.filter (fun value -> value.provider = provider)

        {
            provider = provider
            model = model
            max_tokens = existing |> Option.bind _.max_tokens
            context_window = existing |> Option.bind _.context_window
            reasoning_effort = defaultArg effort (existing |> Option.bind _.reasoning_effort)
            reasoning_summary = existing |> Option.bind _.reasoning_summary
        }
