namespace Galatea.App

module ModelAdapter =

    let wireId = ModelCommon.wireId

    let openAiImg = ModelCommon.openAiImg
    let anthropicImg = ModelCommon.anthropicImg
    let responsesImg = ModelCommon.responsesImg

    let renderSystem = ModelCommon.renderSystem

    let credFingerprint = ModelCommon.credFingerprint
    let reasoningBinding = ModelCommon.reasoningBinding

    let openAiMessages = OpenAiChat.openAiMessages
    let openAiTools = OpenAiChat.openAiTools
    let openAiBody = OpenAiChat.openAiBody
    let openAiStreamReply = OpenAiChat.openAiStreamReply
    let openAi = OpenAiChat.create

    let responsesInput = OpenAiResponses.responsesInput
    let responsesTools = OpenAiResponses.responsesTools
    let responsesBody = OpenAiResponses.responsesBody
    let responsesBodyWith = OpenAiResponses.responsesBodyWith
    let extractResponses = OpenAiResponses.extractResponses
    let responsesStreamReply = OpenAiResponses.responsesStreamReply
    let responses = OpenAiResponses.create

    let anthropicMessages = Anthropic.anthropicMessages
    let anthropicTools = Anthropic.anthropicTools
    let anthropicStreamReply = Anthropic.anthropicStreamReply
    let anthropicBody = Anthropic.anthropicBody
    let isOfficialAnthropic = Anthropic.isOfficialAnthropic
    let anthropicAuth = Anthropic.anthropicAuth
    let anthropic = Anthropic.create

    let activeKindName = ModelRegistry.activeKindName
    let providerLabel = ModelRegistry.providerLabel
    let isRecognized = ModelRegistry.isRecognized
    let defaultBaseUrl = ModelRegistry.defaultBaseUrl
    let discoverModel = ModelRegistry.discoverModel
    let resolve = ModelRegistry.resolve
    let internal fromResolvedConfig = ModelRegistry.fromResolvedConfig
    let fromConfig = ModelRegistry.fromConfig
    let stub = ModelRegistry.stub
