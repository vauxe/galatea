namespace Galatea.Protocol

open Galatea.Core
open System.Text
open System.Text.Json
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow

[<RequireQualifiedAccess>]
type ProviderDto =
    | ApiKey of dialect: ApiKeyDialect * endpoint: string option * source: CredentialSource
    | ChatGpt of authFile: string option

    member this.kind =
        match this with
        | ProviderDto.ApiKey(dialect, _, _) -> dialect.kind
        | ProviderDto.ChatGpt _ -> ProviderKind.ChatGpt

    member this.base_url =
        match this with
        | ProviderDto.ApiKey(_, endpoint, _) -> endpoint
        | ProviderDto.ChatGpt _ -> None

    member this.key_env =
        match this with
        | ProviderDto.ApiKey(_, _, source) -> CredentialSource.environment source
        | ProviderDto.ChatGpt _ -> None

    member this.key_file =
        match this with
        | ProviderDto.ApiKey(_, _, source) -> CredentialSource.file source
        | ProviderDto.ChatGpt _ -> None

    member this.auth_file =
        match this with
        | ProviderDto.ApiKey _ -> None
        | ProviderDto.ChatGpt file -> file

module internal ProviderDto =
    let ofFields
        (kind: ProviderKind)
        endpoint
        (keyEnv: string option)
        (keyFile: string option)
        (authFile: string option)
        =
        match ApiKeyDialect.tryOfKind kind with
        | None when keyEnv.IsSome -> Error "key_env is not used by this provider."
        | None when keyFile.IsSome -> Error "key_file is not used by this provider."
        | None ->
            if
                endpoint
                |> Option.forall (fun url -> ProviderKind.matchesOfficialEndpoint url kind.defaultBaseUrl)
            then
                Ok(ProviderDto.ChatGpt authFile)
            else
                Error "base_url must be https://api.openai.com/v1 for chatgpt."
        | Some _ when authFile.IsSome -> Error "auth_file is not used by this provider."
        | Some dialect ->
            CredentialSource.tryOfFields keyEnv keyFile
            |> Result.map (fun source -> ProviderDto.ApiKey(dialect, endpoint, source))

[<RequireQualifiedAccess>]
type McpHeaderValueDto =
    | Value of string
    | Environment of string
    | File of string

type McpHeaderDto =
    {
        name: string
        value: McpHeaderValueDto
    }

[<RequireQualifiedAccess>]
type McpMountDto =
    | Stdio of
        prefix: string *
        required: bool option *
        read_only: bool option *
        command: string *
        args: string list option *
        env: string list option
    | Http of
        prefix: string *
        required: bool option *
        read_only: bool option *
        url: string *
        auth: CredentialSource option *
        headers: McpHeaderDto list option

    member this.prefix =
        match this with
        | McpMountDto.Stdio(prefix, _, _, _, _, _)
        | McpMountDto.Http(prefix, _, _, _, _, _) -> prefix

    member this.required =
        match this with
        | McpMountDto.Stdio(_, required, _, _, _, _)
        | McpMountDto.Http(_, required, _, _, _, _) -> required

    member this.read_only =
        match this with
        | McpMountDto.Stdio(_, _, readOnly, _, _, _)
        | McpMountDto.Http(_, _, readOnly, _, _, _) -> readOnly

    member this.command =
        match this with
        | McpMountDto.Stdio(_, _, _, command, _, _) -> Some command
        | McpMountDto.Http _ -> None

    member this.args =
        match this with
        | McpMountDto.Stdio(_, _, _, _, args, _) -> args
        | McpMountDto.Http _ -> None

    member this.env =
        match this with
        | McpMountDto.Stdio(_, _, _, _, _, env) -> env
        | McpMountDto.Http _ -> None

    member this.url =
        match this with
        | McpMountDto.Http(_, _, _, url, _, _) -> Some url
        | McpMountDto.Stdio _ -> None

    member this.auth =
        match this with
        | McpMountDto.Http(_, _, _, _, auth, _) -> auth
        | McpMountDto.Stdio _ -> None

    member this.headers =
        match this with
        | McpMountDto.Http(_, _, _, _, _, headers) -> headers
        | McpMountDto.Stdio _ -> None

type PermissionsDto =
    {
        mode: PermissionMode option
        escalation: EscalationPolicy option
        allow_unsandboxed: bool option
        allow: string list option
        ask: string list option
        deny: string list option
        classifier_environment: string list option
        classifier_allow: string list option
        classifier_block: string list option
    }

module PermissionsDto =
    let empty =
        {
            mode = None
            escalation = None
            allow_unsandboxed = None
            allow = None
            ask = None
            deny = None
            classifier_environment = None
            classifier_allow = None
            classifier_block = None
        }

    let validateClassifierEntries name (entries: string list) =
        let path = "$.permissions." + name

        if entries.Length > 64 then
            Error $"{path} must have at most 64 entries."
        else
            entries
            |> List.indexed
            |> traverse (fun (index, entry) ->
                let key = $"{path}[{index}]"
                let value = entry.Trim()

                if value = "" || value.Contains '\u0000' then
                    Error $"{key} must be non-blank and contain no NUL characters."
                else
                    try
                        if Utf8.byteCount value <= 1_024 then
                            Ok value
                        else
                            Error $"{key} must be at most 1024 UTF-8 bytes."
                    with :? EncoderFallbackException ->
                        Error $"{key} must be valid UTF-8 text.")

type HookCommandDto =
    {
        matcher: string option
        command: string
        timeout_ms: int64 option
    }

type HooksDto =
    {
        pre_tool_use: HookCommandDto list option
        post_tool_use: HookCommandDto list option
        stop: HookCommandDto list option
    }

type ShellDto = { pass_env: string list option }

type ModelDto =
    {
        provider: string
        model: string
        max_tokens: int64 option
        context_window: int64 option
        reasoning_effort: string option
        reasoning_summary: ReasoningSummary option
    }

module internal ModelDto =
    let select provider model effort previous =
        let existing = previous |> Option.filter (fun value -> value.provider = provider)

        {
            provider = provider
            model = model
            max_tokens = existing |> Option.bind _.max_tokens
            context_window = existing |> Option.bind _.context_window
            reasoning_effort = defaultArg effort (existing |> Option.bind _.reasoning_effort)
            reasoning_summary = existing |> Option.bind _.reasoning_summary
        }

type ConfigDto =
    {
        providers: Map<string, ProviderDto> option
        model: ModelDto option
        classifier_model: ModelDto option
        shell: ShellDto option
        mcp: McpMountDto list option
        permissions: PermissionsDto option
        hooks: HooksDto option
    }

[<RequireQualifiedAccess>]
type ConfigurationSection =
    | Providers of Map<string, ProviderDto> option
    | Model of ModelDto option
    | ClassifierModel of ModelDto option
    | Permissions of PermissionsDto option
    | Shell of ShellDto option
    | Mcp of McpMountDto list option
    | Hooks of HooksDto option

module ConfigurationSection =
    let key =
        function
        | ConfigurationSection.Providers _ -> "providers"
        | ConfigurationSection.Model _ -> "model"
        | ConfigurationSection.ClassifierModel _ -> "classifier_model"
        | ConfigurationSection.Permissions _ -> "permissions"
        | ConfigurationSection.Shell _ -> "shell"
        | ConfigurationSection.Mcp _ -> "mcp"
        | ConfigurationSection.Hooks _ -> "hooks"

[<RequireQualifiedAccess>]
type SettingsOperation =
    | Get
    | Update
    | Reload
    | Capabilities
    | AvailableModels

module internal ProtocolFields =
    let boundedNonblank maximum =
        JsonCodec.utf8String maximum |> JsonCodec.stringPattern @"\S"

    let identity = boundedNonblank 256

    let profileName = JsonCodec.string |> JsonCodec.stringPattern ProfileName.pattern

    let sizedPage maximum = JsonCodec.intRange 1 maximum

type CapabilityQueryFields =
    {
        session_id: string option
        profile: string option
        query: string
        cursor: string option
        page_size: int
    }

type CapabilityQuery =
    private
    | CapabilityQuery of CapabilityQueryFields

    member this.fields = let (CapabilityQuery fields) = this in fields
    member this.session_id = this.fields.session_id
    member this.profile = this.fields.profile
    member this.cursor = this.fields.cursor
    member this.query = this.fields.query
    member this.page_size = this.fields.page_size

module CapabilityQuery =
    module J = JsonCodec

    let private fields: J.Codec<CapabilityQueryFields> =
        let sessionName = JsonEncodedText.Encode "session_id"
        let profileName = JsonEncodedText.Encode "profile"
        let queryName = JsonEncodedText.Encode "query"
        let cursorName = JsonEncodedText.Encode "cursor"
        let pageSizeName = JsonEncodedText.Encode "page_size"
        let queryCodec = J.stringLength 0 256
        let pageSizeCodec = ProtocolFields.sizedPage 100

        let write (writer: Utf8JsonWriter) (query: CapabilityQueryFields) =
            writer.WriteStartObject()

            match query.session_id with
            | Some session ->
                J.writeName writer "session_id" sessionName
                J.encode ProtocolFields.identity writer session
            | None -> ()

            match query.profile with
            | Some profile ->
                J.writeName writer "profile" profileName
                J.encode ProtocolFields.profileName writer profile
            | None -> ()

            J.writeName writer "query" queryName
            J.encode queryCodec writer query.query

            match query.cursor with
            | Some cursor ->
                J.writeName writer "cursor" cursorName
                J.encode J.string writer cursor
            | None -> ()

            J.writeName writer "page_size" pageSizeName
            J.encode pageSizeCodec writer query.page_size
            writer.WriteEndObject()

        let read path (element: JsonElement) =
            if element.ValueKind <> JsonValueKind.Object then
                J.error path "must be an object"
            else
                let mutable session = ValueNone
                let mutable profile = ValueNone
                let mutable query = ValueNone
                let mutable cursor = ValueNone
                let mutable pageSize = ValueNone
                let mutable firstUnknown = null
                let mutable otherUnknown = null
                let mutable failure = ValueNone
                let mutable properties = element.EnumerateObject()

                while failure.IsNone && properties.MoveNext() do
                    let property = properties.Current

                    if not (StrictJson.validPropertyName property) then
                        failure <- J.invalidPropertyName path
                    elif property.NameEquals sessionName.EncodedUtf8Bytes then
                        failure <- J.storeField path "session_id" property.Value &session
                    elif property.NameEquals profileName.EncodedUtf8Bytes then
                        failure <- J.storeField path "profile" property.Value &profile
                    elif property.NameEquals queryName.EncodedUtf8Bytes then
                        failure <- J.storeField path "query" property.Value &query
                    elif property.NameEquals cursorName.EncodedUtf8Bytes then
                        failure <- J.storeField path "cursor" property.Value &cursor
                    elif property.NameEquals pageSizeName.EncodedUtf8Bytes then
                        failure <- J.storeField path "page_size" property.Value &pageSize
                    else
                        failure <- J.storeUnknown path property &firstUnknown &otherUnknown

                match failure with
                | ValueSome detail -> Error detail
                | ValueNone ->
                    match firstUnknown with
                    | null ->
                        let size = J.readPresent path "page_size" pageSizeCodec pageSize &failure
                        let after = J.readOptional path "cursor" J.string cursor &failure
                        let text = J.readPresent path "query" queryCodec query &failure

                        let profileName =
                            J.readOptional path "profile" ProtocolFields.profileName profile &failure

                        let sessionId =
                            J.readOptional path "session_id" ProtocolFields.identity session &failure

                        J.checkRequired path "query" query &failure
                        J.checkRequired path "page_size" pageSize &failure

                        match failure with
                        | ValueSome detail -> Error detail
                        | ValueNone ->
                            Ok
                                {
                                    session_id = sessionId
                                    profile = profileName
                                    query = text
                                    cursor = after
                                    page_size = size
                                }
                    | name -> J.fieldError path name "is not a known field"

        J.codec write read
        |> J.exclusiveFields "session_id" "profile" (fun query -> query.session_id.IsSome && query.profile.IsSome)

    let create input =
        JsonCodec.checkValue fields input |> Result.map CapabilityQuery

    let internal codec = JsonCodec.imap CapabilityQuery _.fields fields

[<RequireQualifiedAccess>]
type SettingsRequest =
    | Get of workdir: string option
    | Update of expectedVersion: string * sections: ConfigurationSection list
    | Reload
    | Capabilities of CapabilityQuery
    | AvailableModels of provider: ProviderName option

module SettingsRequest =
    let operation =
        function
        | SettingsRequest.Get _ -> SettingsOperation.Get
        | SettingsRequest.Update _ -> SettingsOperation.Update
        | SettingsRequest.Reload -> SettingsOperation.Reload
        | SettingsRequest.Capabilities _ -> SettingsOperation.Capabilities
        | SettingsRequest.AvailableModels _ -> SettingsOperation.AvailableModels

[<RequireQualifiedAccess>]
type ProviderConnection =
    | ApiKey of dialect: ApiKeyDialect * base_url: string * source: CredentialSource
    | ChatGpt of authFile: string option

    static member internal Resolve(registration: ProviderDto) =
        match registration with
        | ProviderDto.ApiKey(dialect, endpoint, source) ->
            ProviderConnection.ApiKey(dialect, defaultArg endpoint dialect.kind.defaultBaseUrl, source)
        | ProviderDto.ChatGpt file -> ProviderConnection.ChatGpt file

type ProviderSettings =
    {
        provider: string
        connection: ProviderConnection
        model: string
        context_window: int64
        reasoning_effort: string option
    }

    member this.kind =
        match this.connection with
        | ProviderConnection.ApiKey(dialect, _, _) -> dialect.kind
        | ProviderConnection.ChatGpt _ -> ProviderKind.ChatGpt

    member this.base_url =
        match this.connection with
        | ProviderConnection.ApiKey(_, endpoint, _) -> endpoint
        | ProviderConnection.ChatGpt _ -> ProviderKind.ChatGpt.defaultBaseUrl

    member this.key_env =
        match this.connection with
        | ProviderConnection.ApiKey(_, _, source) -> CredentialSource.environment source
        | ProviderConnection.ChatGpt _ -> None

    member this.key_file =
        match this.connection with
        | ProviderConnection.ApiKey(_, _, source) -> CredentialSource.file source
        | ProviderConnection.ChatGpt _ -> None

    member this.auth_file =
        match this.connection with
        | ProviderConnection.ApiKey _ -> None
        | ProviderConnection.ChatGpt file -> file

type ProjectSettings =
    {
        workdir: string
        context_window: int64 option
        provider: string
        model: string
        reasoning_effort: string option
    }

type ProviderReadiness =
    {
        credential_present: bool
        status: string
    }

type AvailableModel = Galatea.App.Common.AvailableModel

type AvailableModelsReply =
    {
        provider: string option
        models: AvailableModel list
    }

type SettingsSnapshot =
    {
        version: string
        saved: ProviderSettings option
        config: ConfigDto
        provider_models: Map<string, string list>
        provider_readiness: Map<string, ProviderReadiness>
        project: ProjectSettings option
        restart_required: bool
        notices: string list option
    }

module internal SettingsSnapshot =
    let noModelNotice =
        "No model is configured. Open /config to choose a provider and model."
