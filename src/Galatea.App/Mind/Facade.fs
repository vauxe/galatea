namespace Galatea.App

module MindAdapter =

    let wireId = MindCommon.wireId

    let openAiImg = MindCommon.openAiImg
    let anthropicImg = MindCommon.anthropicImg
    let responsesImg = MindCommon.responsesImg

    let renderSystem = MindCommon.renderSystem

    let openAiMessages = OpenAiChat.openAiMessages
    let openAiTools = OpenAiChat.openAiTools
    let openAiBody = OpenAiChat.openAiBody
    let openAiStreamReply = OpenAiChat.openAiStreamReply
    let openAi = OpenAiChat.create

    let responsesInput = OpenAiResponses.responsesInput
    let responsesTools = OpenAiResponses.responsesTools
    let responsesBody = OpenAiResponses.responsesBody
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

    let activeKindName = MindRegistry.activeKindName
    let isRecognized = MindRegistry.isRecognized
    let defaultBaseUrl = MindRegistry.defaultBaseUrl
    let discoverModel = MindRegistry.discoverModel
    let resolve = MindRegistry.resolve
    let internal fromResolvedConfig = MindRegistry.fromResolvedConfig
    let fromConfig = MindRegistry.fromConfig
    let stub = MindRegistry.stub
