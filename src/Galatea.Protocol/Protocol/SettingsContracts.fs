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

    let profileName =
        JsonCodec.string
        |> JsonCodec.stringPattern (@"^(?!all(?![\s\S]))" + RequestChecks.profileNamePattern)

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
