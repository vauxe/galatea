namespace Galatea.Protocol

open System
open System.Collections.Generic
open System.Text.Json
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow

type ProviderDto =
    {
        kind: string
        base_url: string option
        key_env: string option
        key_file: string option
        auth_file: string option
    }

type ModelDto =
    {
        provider: string
        model: string
        max_tokens: int64 option
        context_window: int64 option
        reasoning_effort: string option
        reasoning_summary: string option
    }

type McpAuthDto =
    {
        env: string option
        file: string option
    }

type McpMountDto =
    {
        prefix: string
        required: bool option
        auth: McpAuthDto option
        command: string option
        args: string list option
        env: string list option
        url: string option
    }

type PermissionsDto =
    {
        mode: string option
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

[<RequireQualifiedAccess; WireContract("")>]
type ConfigurationSection =
    | [<WireCase("", "providers?")>] Providers of Map<string, ProviderDto> option
    | [<WireCase("", "model?")>] Model of ModelDto option
    | [<WireCase("", "classifier_model?")>] ClassifierModel of ModelDto option
    | [<WireCase("", "permissions?")>] Permissions of PermissionsDto option
    | [<WireCase("", "shell?")>] Shell of ShellDto option
    | [<WireCase("", "mcp?")>] Mcp of McpMountDto list option
    | [<WireCase("", "hooks?")>] Hooks of HooksDto option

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

[<WireContract("")>]
type CapabilityQuery =
    {
        session_id: string option
        profile: string option
        [<WireField("query=\"\"")>]
        query: string
        cursor: string option
        [<WireField("page_size=30")>]
        page_size: int
    }

[<RequireQualifiedAccess; WireContract("operation", "kind", "id")>]
type SettingsRequest =
    | Get of workdir: string option
    | [<WireCase("update", "expected_version", "values*")>] Update of
        expectedVersion: string *
        sections: ConfigurationSection list
    | Reload
    | [<WireCase("capabilities", "")>] Capabilities of CapabilityQuery
    | AvailableModels of provider: string option

module SettingsRequest =
    let operation =
        function
        | SettingsRequest.Get _ -> SettingsOperation.Get
        | SettingsRequest.Update _ -> SettingsOperation.Update
        | SettingsRequest.Reload -> SettingsOperation.Reload
        | SettingsRequest.Capabilities _ -> SettingsOperation.Capabilities
        | SettingsRequest.AvailableModels _ -> SettingsOperation.AvailableModels

    let validate request =
        result {
            match request with
            | SettingsRequest.Update(expected, sections) ->
                do! check (not (RequestChecks.isBlank expected)) "$.expected_version must not be empty."
                do! check (not sections.IsEmpty) "$.values must contain at least one section."
            | SettingsRequest.Capabilities query ->
                do! check (query.query.Length <= 256) "$.query is too long."
                let! _ = RequestChecks.size "$.page_size" 30 100 (Some(int64 query.page_size))
                let! _ = traverseOption (RequestChecks.identity "$.session_id") query.session_id
                let! _ = traverseOption (RequestChecks.profileName "$.profile") query.profile
                do! check (query.session_id.IsNone || query.profile.IsNone) "$.profile is only available for drafts."
            | SettingsRequest.AvailableModels(Some provider) ->
                do!
                    check
                        (provider.Length >= 1
                         && provider.Length <= 64
                         && Seq.forall (fun c -> Char.IsAsciiLetterOrDigit c || c = '_' || c = '-') provider)
                        "$.provider must name a configured ChatGPT or Anthropic provider."
            | _ -> ()

            return request
        }

    let decode root =
        HostJson.decode<SettingsRequest> root |> Result.bind validate

type ProviderSettings =
    {
        provider: string
        kind: ProviderKind
        model: string
        base_url: string
        key_env: string option
        key_file: string option
        auth_file: string option
        context_window: int64
        max_tokens: int64
        reasoning_effort: string option
        reasoning_summary: string option
    }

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
