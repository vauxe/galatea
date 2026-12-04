namespace Galatea.App.Common

open System
open System.Text.Json.Serialization

[<RequireQualifiedAccess; JsonConverter(typeof<WireValueConverter>)>]
type ProviderKind =
    | [<WireName("anthropic")>] Anthropic
    | [<WireName("openai")>] OpenAi
    | [<WireName("openai-compat")>] OpenAiCompat
    | [<WireName("chatgpt")>] ChatGpt

    member this.key = WireValues.key this

    member this.defaultBaseUrl =
        match this with
        | ProviderKind.Anthropic -> "https://api.anthropic.com"
        | ProviderKind.OpenAi
        | ProviderKind.OpenAiCompat
        | ProviderKind.ChatGpt -> "https://api.openai.com/v1"

    static member tryParse value =
        WireValues.tryParse<ProviderKind> value
        |> ResultWorkflow.ofOption "Unknown model dialect."

    interface IWireValue<ProviderKind> with
        member this.key = this.key

        static member parse value =
            ProviderKind.tryParse value
            |> Result.mapError (fun _ -> "is not a known model dialect.")

module ProviderKind =
    let normalizeEndpoint (endpoint: string) =
        match Uri.TryCreate(endpoint.Trim(), UriKind.Absolute) with
        | true, NonNull uri when
            (uri.Scheme = "http" || uri.Scheme = "https")
            && uri.UserInfo = ""
            && uri.Query = ""
            && uri.Fragment = ""
            ->
            let origin = uri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped)
            Some(origin + uri.AbsolutePath.TrimEnd('/'))
        | _ -> None

    let matchesOfficialEndpoint endpoint =
        let normalized = normalizeEndpoint endpoint

        fun official ->
            normalized
            |> Option.exists (fun url -> String.Equals(url, official, StringComparison.Ordinal))

[<RequireQualifiedAccess>]
type ReasoningSummary =
    | Auto
    | Concise
    | Detailed
    | None
    | Summarized
    | Omitted

    member this.key =
        match this with
        | ReasoningSummary.Auto -> "auto"
        | ReasoningSummary.Concise -> "concise"
        | ReasoningSummary.Detailed -> "detailed"
        | ReasoningSummary.None -> "none"
        | ReasoningSummary.Summarized -> "summarized"
        | ReasoningSummary.Omitted -> "omitted"

module ReasoningSummary =
    let allowed =
        function
        | ProviderKind.OpenAi
        | ProviderKind.ChatGpt ->
            [
                ReasoningSummary.Auto
                ReasoningSummary.Concise
                ReasoningSummary.Detailed
                ReasoningSummary.None
            ]
        | ProviderKind.Anthropic -> [ ReasoningSummary.Summarized; ReasoningSummary.Omitted ]
        | ProviderKind.OpenAiCompat -> []

    let visible =
        function
        | Some(ReasoningSummary.None | ReasoningSummary.Omitted) -> false
        | _ -> true
