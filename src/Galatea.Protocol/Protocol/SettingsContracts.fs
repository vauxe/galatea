namespace Galatea.Protocol

open System
open System.Collections.Generic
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

type ModelDto =
    {
        provider: string
        model: string
        max_tokens: int64 option
        context_window: int64 option
        reasoning_effort: string option
        reasoning_summary: ReasoningSummary option
    }

[<RequireQualifiedAccess>]
type McpMountDto =
    | Stdio of
        prefix: string *
        required: bool option *
        command: string *
        args: string list option *
        env: string list option
    | Http of prefix: string * required: bool option * url: string * auth: CredentialSource option

    member this.prefix =
        match this with
        | McpMountDto.Stdio(prefix, _, _, _, _)
        | McpMountDto.Http(prefix, _, _, _) -> prefix

    member this.required =
        match this with
        | McpMountDto.Stdio(_, required, _, _, _)
        | McpMountDto.Http(_, required, _, _) -> required

    member this.command =
        match this with
        | McpMountDto.Stdio(_, _, command, _, _) -> Some command
        | McpMountDto.Http _ -> None

    member this.args =
        match this with
        | McpMountDto.Stdio(_, _, _, args, _) -> args
        | McpMountDto.Http _ -> None

    member this.env =
        match this with
        | McpMountDto.Stdio(_, _, _, _, env) -> env
        | McpMountDto.Http _ -> None

    member this.url =
        match this with
        | McpMountDto.Http(_, _, url, _) -> Some url
        | McpMountDto.Stdio _ -> None

    member this.auth =
        match this with
        | McpMountDto.Http(_, _, _, auth) -> auth
        | McpMountDto.Stdio _ -> None

type PermissionsDto =
    {
        mode: SessionPermissionMode option
        allow_unsandboxed: bool option
        allow: string list option
        ask: string list option
        deny: string list option
    }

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

module SettingsOperation =
    let name =
        function
        | SettingsOperation.Get -> "get"
        | SettingsOperation.Update -> "update"
        | SettingsOperation.Reload -> "reload"
        | SettingsOperation.Capabilities -> "capabilities"
        | SettingsOperation.AvailableModels -> "available_models"

module internal ProtocolFields =
    let boundedNonblank maximum =
        JsonCodec.utf8String maximum |> JsonCodec.stringPattern @"\S"

    let identity = boundedNonblank 256

    let profileName = JsonCodec.string |> JsonCodec.stringPattern ProfileName.pattern

    let sizedPage maximum =
        JsonCodec.intRange 1 maximum |> JsonCodec.refine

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
    let private fields =
        JsonCodec.record (fun session_id profile query cursor page_size ->
            {
                session_id = session_id
                profile = profile
                query = query
                cursor = cursor
                page_size = page_size
            })
        |> JsonCodec.opt "session_id" ProtocolFields.identity (fun (x: CapabilityQueryFields) -> x.session_id)
        |> JsonCodec.opt "profile" ProtocolFields.profileName _.profile
        |> JsonCodec.req "query" (JsonCodec.stringLength 0 256 |> JsonCodec.refine) _.query
        |> JsonCodec.opt "cursor" JsonCodec.string _.cursor
        |> JsonCodec.req "page_size" (ProtocolFields.sizedPage 100) _.page_size
        |> JsonCodec.objectCodec
        |> JsonCodec.exclusiveFields "session_id" "profile" (fun query ->
            query.session_id.IsSome && query.profile.IsSome)

    let create input =
        JsonCodec.checkValue fields input |> Result.map CapabilityQuery

    let internal codec =
        JsonCodec.imap CapabilityQuery _.fields fields
        |> JsonCodec.named "CapabilityQuery"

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
        max_tokens: int64
        reasoning_effort: string option
        reasoning_summary: ReasoningSummary option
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

type ChatGptReadiness =
    {
        status: string
        next_command: string option
        can_query: bool
        email: string option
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
        default_chatgpt: ChatGptReadiness option
        preset_env_present: string list
        project: ProjectSettings option
        model_choices: string list
        reasoning_choices: string list
        restart_required: bool
        notices: string list option
    }

module internal SettingsSnapshot =
    let noModelNotice =
        "No model is configured. Open /config to choose a provider and model."
