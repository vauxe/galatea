namespace Galatea.App.Common


type ProviderPreset =
    { name: string
      label: string
      kind: ProviderKind
      keyEnvironment: string option
      baseUrl: string option
      model: string option }

module ProviderPresets =
    let anthropic =
        { name = "anthropic"
          label = "Anthropic"
          kind = ProviderKind.Anthropic
          keyEnvironment = Some "ANTHROPIC_API_KEY"
          baseUrl = None
          model = Some "claude-opus-5-5" }

    let openAi =
        { name = "openai"
          label = "OpenAI"
          kind = ProviderKind.OpenAi
          keyEnvironment = Some "OPENAI_API_KEY"
          baseUrl = None
          model = Some "gpt-6.2-astra" }

    let deepSeek =
        { name = "deepseek"
          label = "DeepSeek"
          kind = ProviderKind.OpenAiCompat
          keyEnvironment = Some "DEEPSEEK_API_KEY"
          baseUrl = Some "https://api.deepseek.com/v1"
          model = Some "deepseek-flash" }

    let compatible =
        { name = "openai-compat"
          label = "OpenAI-Compatible"
          kind = ProviderKind.OpenAiCompat
          keyEnvironment = None
          baseUrl = None
          model = None }

    let chatGpt =
        { name = "chatgpt"
          label = "ChatGPT"
          kind = ProviderKind.ChatGpt
          keyEnvironment = None
          baseUrl = None
          model = Some "gpt-6.2-astra" }

    let all = [ anthropic; openAi; deepSeek; compatible; chatGpt ]

    let keyEnvironments = all |> List.choose _.keyEnvironment |> List.distinct


    let chatGptAuthPreset = "CHATGPT_AUTH_FILE"
