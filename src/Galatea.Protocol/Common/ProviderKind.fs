namespace Galatea.App.Common

open System
open System.Text.Json.Serialization

[<RequireQualifiedAccess>]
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

    static member internal ofWireKey =
        function
        | "anthropic" -> Some ProviderKind.Anthropic
        | "openai" -> Some ProviderKind.OpenAi
        | "openai-compat" -> Some ProviderKind.OpenAiCompat
        | "chatgpt" -> Some ProviderKind.ChatGpt
        | _ -> None

    member this.defaultBaseUrl =
        match this with
        | ProviderKind.Anthropic -> "https://api.anthropic.com"
        | ProviderKind.OpenAi
        | ProviderKind.OpenAiCompat
        | ProviderKind.ChatGpt -> "https://api.openai.com/v1"

    static member tryParse value =
        ProviderKind.ofWireKey value |> ResultWorkflow.ofOption "Unknown model dialect."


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
