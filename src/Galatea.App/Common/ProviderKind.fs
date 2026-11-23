namespace Galatea.App.Common

open System.Text.Json.Serialization

[<RequireQualifiedAccess; JsonConverter(typeof<WireValueConverter>)>]
type ProviderKind =
    | Anthropic
    | OpenAi
    | OpenAiCompat
    | ChatGpt

    member this.key =
        match this with
        | ProviderKind.Anthropic -> "anthropic"
        | ProviderKind.OpenAi -> "openai"
        | ProviderKind.OpenAiCompat -> "openai-compat"
        | ProviderKind.ChatGpt -> "chatgpt"

    static member tryParse value =
        match value with
        | "anthropic" -> Ok ProviderKind.Anthropic
        | "openai" -> Ok ProviderKind.OpenAi
        | "openai-compat" -> Ok ProviderKind.OpenAiCompat
        | "chatgpt" -> Ok ProviderKind.ChatGpt
        | _ -> Error "Unknown model dialect."

    interface IWireValue<ProviderKind> with
        member this.key = this.key

        static member parse value =
            ProviderKind.tryParse value
            |> Result.mapError (fun _ -> "is not a known model dialect.")
