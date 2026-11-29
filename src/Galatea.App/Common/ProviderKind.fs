namespace Galatea.App.Common

open System.Text.Json.Serialization

[<RequireQualifiedAccess; JsonConverter(typeof<WireValueConverter>)>]
type ProviderKind =
    | [<WireName("anthropic")>] Anthropic
    | [<WireName("openai")>] OpenAi
    | [<WireName("openai-compat")>] OpenAiCompat
    | [<WireName("chatgpt")>] ChatGpt

    member this.key = WireValues.key this

    static member tryParse value =
        WireValues.tryParse<ProviderKind> value
        |> ResultWorkflow.ofOption "Unknown model dialect."

    interface IWireValue<ProviderKind> with
        member this.key = this.key

        static member parse value =
            ProviderKind.tryParse value
            |> Result.mapError (fun _ -> "is not a known model dialect.")
