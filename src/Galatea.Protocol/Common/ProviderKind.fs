namespace Galatea.App.Common

open System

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

    static member internal values =
        [
            ProviderKind.Anthropic
            ProviderKind.OpenAi
            ProviderKind.OpenAiCompat
            ProviderKind.ChatGpt
        ]

    member this.defaultBaseUrl =
        match this with
        | ProviderKind.Anthropic -> "https://api.anthropic.com"
        | ProviderKind.OpenAi
        | ProviderKind.OpenAiCompat
        | ProviderKind.ChatGpt -> "https://api.openai.com/v1"

    static member tryParse value =
        ProviderKind.values
        |> List.tryFind (fun kind -> kind.key = value)
        |> ResultWorkflow.ofOption "Unknown model dialect."


module ProviderKind =
    let normalizeEndpoint (endpoint: string) =
        match Uri.TryCreate(endpoint.Trim(), UriKind.Absolute) with
        | true, NonNull uri when
            (uri.Scheme = "http" || uri.Scheme = "https")
            && uri.Host.Length > 0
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

    let isDefaultEndpoint (kind: ProviderKind) endpoint =
        let matches = matchesOfficialEndpoint endpoint

        matches kind.defaultBaseUrl
        || (kind = ProviderKind.Anthropic && matches (kind.defaultBaseUrl + "/v1"))

[<RequireQualifiedAccess>]
type ApiKeyDialect =
    | Anthropic
    | OpenAi
    | OpenAiCompat

    member this.kind =
        match this with
        | ApiKeyDialect.Anthropic -> ProviderKind.Anthropic
        | ApiKeyDialect.OpenAi -> ProviderKind.OpenAi
        | ApiKeyDialect.OpenAiCompat -> ProviderKind.OpenAiCompat

    static member tryOfKind =
        function
        | ProviderKind.Anthropic -> Some ApiKeyDialect.Anthropic
        | ProviderKind.OpenAi -> Some ApiKeyDialect.OpenAi
        | ProviderKind.OpenAiCompat -> Some ApiKeyDialect.OpenAiCompat
        | ProviderKind.ChatGpt -> None

[<RequireQualifiedAccess>]
type CredentialSource =
    | Environment of name: string
    | File of path: string

module CredentialSource =
    let environment =
        function
        | CredentialSource.Environment name -> Some name
        | CredentialSource.File _ -> None

    let file =
        function
        | CredentialSource.Environment _ -> None
        | CredentialSource.File path -> Some path

    let tryOfFields environment file =
        match environment, file with
        | Some name, None -> Ok(CredentialSource.Environment name)
        | None, Some path -> Ok(CredentialSource.File path)
        | _ -> Error "requires exactly one credential source."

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
    let internal values =
        [
            ReasoningSummary.Auto
            ReasoningSummary.Concise
            ReasoningSummary.Detailed
            ReasoningSummary.None
            ReasoningSummary.Summarized
            ReasoningSummary.Omitted
        ]

    let tryOfKey key =
        List.tryFind (fun (summary: ReasoningSummary) -> summary.key = key) values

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

module ChatGptLocal =
    [<RequireQualifiedAccess>]
    type LocalState =
        | Unregistered
        | SignedOut
        | ConsentRequired
        | Refreshable
        | Expired
        | RefreshPending
        | Invalid
        | Ready

    type LocalStatus =
        {
            state: LocalState
            email: string option
        }

    type LoginPrompt =
        {
            url: string
            sshCommand: string option
            browserOpened: bool
        }
