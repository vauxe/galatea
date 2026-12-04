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
    let anthropic =
        {
            name = "anthropic"
            label = "Anthropic"
            kind = ProviderKind.Anthropic
            keyEnvironment = Some "ANTHROPIC_API_KEY"
            baseUrl = None
            model = Some "claude-opus-5-5"
        }

    let openAi =
        {
            name = "openai"
            label = "OpenAI"
            kind = ProviderKind.OpenAi
            keyEnvironment = Some "OPENAI_API_KEY"
            baseUrl = None
            model = Some "gpt-6.2-astra"
        }

    let compatible =
        {
            name = "openai-compat"
            label = "OpenAI-Compatible"
            kind = ProviderKind.OpenAiCompat
            keyEnvironment = None
            baseUrl = None
            model = None
        }

    let chatGpt =
        {
            name = "chatgpt"
            label = "ChatGPT"
            kind = ProviderKind.ChatGpt
            keyEnvironment = None
            baseUrl = None
            model = Some "gpt-6.2-astra"
        }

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
            "qwen-plus"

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

    let forCharacter id =
        officialCompatible |> List.tryFind (fun preset -> preset.name = id)

    let internationalEndpoint preset =
        if preset = qwen then
            Some "https://dashscope-intl.aliyuncs.com/compatible-mode/v1"
        elif preset = kimi then
            Some "https://api.moonshot.ai/v1"
        elif preset = glm then
            Some "https://api.z.ai/api/paas/v4"
        else
            None

    let officialCompatibleAt (endpoint: string option) =
        endpoint
        |> Option.bind (fun url ->
            let matches = ProviderKind.matchesOfficialEndpoint url

            officialCompatible
            |> List.tryFind (fun preset ->
                Option.exists matches preset.baseUrl
                || Option.exists matches (internationalEndpoint preset)))

    let savedCompatible name endpoint =
        officialCompatibleAt endpoint
        |> Option.orElseWith (fun () ->
            officialCompatible
            |> List.tryFind (fun preset -> String.Equals(name, preset.name, StringComparison.OrdinalIgnoreCase)))

    let characterForKindAndEndpoint kind name endpoint =
        match kind with
        | ProviderKind.Anthropic -> Some "claude"
        | ProviderKind.OpenAi
        | ProviderKind.ChatGpt -> Some "gpt"
        | ProviderKind.OpenAiCompat -> savedCompatible name endpoint |> Option.map _.name

    let keyEnvironments = all |> List.choose _.keyEnvironment |> List.distinct

    let chatGptAuthPreset = "CHATGPT_AUTH_FILE"
