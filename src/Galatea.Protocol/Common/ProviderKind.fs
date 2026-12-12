namespace Galatea.App.Common

open System
open System.Text
open System.Text.Json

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

type AvailableModel =
    {
        slug: string
        display_name: string
        reasoning_levels: string list option
        context_window: int64 option
        default_reasoning_level: string option
    }

module AvailableModel =
    module J = JsonCodec

    let codec: JsonCodec.Codec<AvailableModel> =
        let slugName = JsonEncodedText.Encode "slug"
        let displayName = JsonEncodedText.Encode "display_name"
        let levelsName = JsonEncodedText.Encode "reasoning_levels"
        let contextName = JsonEncodedText.Encode "context_window"
        let defaultLevelName = JsonEncodedText.Encode "default_reasoning_level"
        let levelsCodec = J.list J.string

        let write (writer: Utf8JsonWriter) (model: AvailableModel) =
            writer.WriteStartObject()
            J.writeName writer "slug" slugName
            J.encode J.string writer model.slug
            J.writeName writer "display_name" displayName
            J.encode J.string writer model.display_name

            match model.reasoning_levels with
            | Some levels ->
                J.writeName writer "reasoning_levels" levelsName
                J.encode levelsCodec writer levels
            | None -> ()

            match model.context_window with
            | Some context ->
                J.writeName writer "context_window" contextName
                J.encode J.int64 writer context
            | None -> ()

            match model.default_reasoning_level with
            | Some level ->
                J.writeName writer "default_reasoning_level" defaultLevelName
                J.encode J.string writer level
            | None -> ()

            writer.WriteEndObject()

        let read path (element: JsonElement) =
            if element.ValueKind <> JsonValueKind.Object then
                J.error path "must be an object"
            else
                let mutable slug = ValueNone
                let mutable display = ValueNone
                let mutable levels = ValueNone
                let mutable context = ValueNone
                let mutable defaultLevel = ValueNone
                let mutable firstUnknown = null
                let mutable otherUnknown = null
                let mutable failure = ValueNone
                let mutable properties = element.EnumerateObject()

                while failure.IsNone && properties.MoveNext() do
                    let property = properties.Current

                    if not (StrictJson.validPropertyName property) then
                        failure <- J.invalidPropertyName path
                    elif property.NameEquals slugName.EncodedUtf8Bytes then
                        failure <- J.storeField path "slug" property.Value &slug
                    elif property.NameEquals displayName.EncodedUtf8Bytes then
                        failure <- J.storeField path "display_name" property.Value &display
                    elif property.NameEquals levelsName.EncodedUtf8Bytes then
                        failure <- J.storeField path "reasoning_levels" property.Value &levels
                    elif property.NameEquals contextName.EncodedUtf8Bytes then
                        failure <- J.storeField path "context_window" property.Value &context
                    elif property.NameEquals defaultLevelName.EncodedUtf8Bytes then
                        failure <- J.storeField path "default_reasoning_level" property.Value &defaultLevel
                    else
                        failure <- J.storeUnknown path property &firstUnknown &otherUnknown

                match failure with
                | ValueSome detail -> Error detail
                | ValueNone ->
                    match firstUnknown with
                    | null ->
                        let defaultReasoningLevel =
                            J.readOptional path "default_reasoning_level" J.string defaultLevel &failure

                        let contextWindow = J.readOptional path "context_window" J.int64 context &failure

                        let reasoningLevels =
                            J.readOptional path "reasoning_levels" levelsCodec levels &failure

                        let displayText = J.readPresent path "display_name" J.string display &failure
                        let modelSlug = J.readPresent path "slug" J.string slug &failure
                        J.checkRequired path "slug" slug &failure
                        J.checkRequired path "display_name" display &failure

                        match failure with
                        | ValueSome detail -> Error detail
                        | ValueNone ->
                            Ok
                                {
                                    slug = modelSlug
                                    display_name = displayText
                                    reasoning_levels = reasoningLevels
                                    context_window = contextWindow
                                    default_reasoning_level = defaultReasoningLevel
                                }
                    | name -> J.fieldError path name "is not a known field"

        J.codec write read

    let bounded (project: 'a -> AvailableModel) (models: 'a seq) =
        let valid limit value =
            not (String.IsNullOrWhiteSpace value || Seq.exists Char.IsControl value)
            && Encoding.UTF8.GetByteCount value <= limit

        let mutable usedBytes = 2

        models
        |> Seq.filter (fun item ->
            let model = project item
            valid 256 model.slug && valid 512 model.display_name)
        |> Seq.distinctBy (fun item -> (project item).slug)
        |> Seq.truncate 1000
        |> Seq.takeWhile (fun item ->
            // Reserve room for the IPC envelope using the escaped model payload size.
            usedBytes <- usedBytes + 1 + (JsonCodec.encodeToBytes codec (project item)).Length
            usedBytes <= 768 * 1024)
        |> Seq.toList
