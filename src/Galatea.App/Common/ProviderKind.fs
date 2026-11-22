namespace Galatea.App.Common

open System.Text.Json.Serialization

[<RequireQualifiedAccess; JsonConverter(typeof<WireValueConverter>)>]
type ProviderKind =
    | Stub
    | Responses
    | Chat
    | Anthropic
    | ChatGpt
    | DeepSeekChat
    | DeepSeekResponses

    member this.key =
        match this with
        | ProviderKind.Stub -> "stub"
        | ProviderKind.Responses -> "openai-responses"
        | ProviderKind.Chat -> "openai-chat"
        | ProviderKind.Anthropic -> "anthropic"
        | ProviderKind.ChatGpt -> "openai-chatgpt"
        | ProviderKind.DeepSeekChat -> "deepseek-chat"
        | ProviderKind.DeepSeekResponses -> "deepseek-responses"

    static member tryParse value =
        match value with
        | "stub" -> Ok ProviderKind.Stub
        | "openai-responses" -> Ok ProviderKind.Responses
        | "openai-chat" -> Ok ProviderKind.Chat
        | "anthropic" -> Ok ProviderKind.Anthropic
        | "openai-chatgpt" -> Ok ProviderKind.ChatGpt
        | "deepseek-chat" -> Ok ProviderKind.DeepSeekChat
        | "deepseek-responses" -> Ok ProviderKind.DeepSeekResponses
        | _ -> Error "Unknown model dialect."

    interface IWireValue<ProviderKind> with
        member this.key = this.key

        static member parse value =
            ProviderKind.tryParse value
            |> Result.mapError (fun _ -> "is not a known model dialect.")
