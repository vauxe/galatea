namespace Galatea.Protocol

open System
open System.Collections.Generic
open System.Text.Json
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow

type ProviderDto =
    { kind: string
      base_url: string option
      key_env: string option
      auth_file: string option }

type ModelDto =
    { provider: string
      model: string
      max_tokens: int64 option
      context_window: int64 option
      reasoning_effort: string option }

type McpAuthDto =
    { env: string option
      file: string option }

type McpMountDto =
    { prefix: string
      required: bool option
      auth: McpAuthDto option
      command: string option
      args: string list option
      env: string list option
      url: string option }

type PermissionsDto =
    { mode: string option
      allow: string list option
      ask: string list option
      deny: string list option }

type HookCommandDto =
    { matcher: string option
      command: string
      timeout_ms: int64 option }

type HooksDto =
    { pre_tool_use: HookCommandDto list option
      post_tool_use: HookCommandDto list option
      stop: HookCommandDto list option }

type ShellDto = { pass_env: string list option }

type ConfigDto =
    { providers: Map<string, ProviderDto> option
      model: ModelDto option
      classifier_model: ModelDto option
      shell: ShellDto option
      mcp: McpMountDto list option
      permissions: PermissionsDto option
      hooks: HooksDto option }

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

    let value =
        function
        | ConfigurationSection.Providers value -> HostJson.serializeToElement value
        | ConfigurationSection.Model value -> HostJson.serializeToElement value
        | ConfigurationSection.ClassifierModel value -> HostJson.serializeToElement value
        | ConfigurationSection.Permissions value -> HostJson.serializeToElement value
        | ConfigurationSection.Shell value -> HostJson.serializeToElement value
        | ConfigurationSection.Mcp value -> HostJson.serializeToElement value
        | ConfigurationSection.Hooks value -> HostJson.serializeToElement value

    let private decodeField (field: JsonProperty) =
        let decode make =
            if field.Value.ValueKind = JsonValueKind.Null then
                Ok(make None)
            else
                StrictJson.decodeMember ("$.values." + field.Name) field.Value
                |> Result.map (Some >> make)

        match field.Name with
        | "providers" -> decode ConfigurationSection.Providers
        | "model" -> decode ConfigurationSection.Model
        | "classifier_model" -> decode ConfigurationSection.ClassifierModel
        | "permissions" -> decode ConfigurationSection.Permissions
        | "shell" -> decode ConfigurationSection.Shell
        | "mcp" -> decode ConfigurationSection.Mcp
        | "hooks" -> decode ConfigurationSection.Hooks
        | name -> Error("$.values." + name + " is not a known section.")

    let decode (root: JsonElement) =
        if root.ValueKind <> JsonValueKind.Object then
            Error "$.values must be an object."
        else
            match root.EnumerateObject() |> Seq.toList with
            | [] -> Error "$.values must contain at least one section."
            | fields -> traverse decodeField fields

[<RequireQualifiedAccess>]
type SettingsOperation =
    | Get
    | Update
    | Reload
    | Capabilities

module SettingsOperation =
    let name =
        function
        | SettingsOperation.Get -> "get"
        | SettingsOperation.Update -> "update"
        | SettingsOperation.Reload -> "reload"
        | SettingsOperation.Capabilities -> "capabilities"

type CapabilityQuery =
    { session_id: string
      query: string
      cursor: string option
      page_size: int }

[<RequireQualifiedAccess>]
type SettingsRequest =
    | Get of workdir: string option
    | Update of expectedVersion: string * sections: ConfigurationSection list
    | Reload
    | Capabilities of CapabilityQuery

/// Shapes of the `settings` requests. Field names are the JSON member names.
/// `values` members are `JsonElement` so that null (restore the default) differs from a value.
module SettingsWire =
    type Get =
        { kind: string
          id: string
          operation: string
          workdir: string option }

    type Update =
        { kind: string
          id: string
          operation: string
          expected_version: string
          values: JsonElement }

    type Reload =
        { kind: string
          id: string
          operation: string }

    type Capabilities =
        { kind: string
          id: string
          operation: string
          session_id: string
          query: string option
          cursor: string option
          page_size: int64 option }

module SettingsRequest =
    let operation =
        function
        | SettingsRequest.Get _ -> SettingsOperation.Get
        | SettingsRequest.Update _ -> SettingsOperation.Update
        | SettingsRequest.Reload -> SettingsOperation.Reload
        | SettingsRequest.Capabilities _ -> SettingsOperation.Capabilities

    let private nonBlank (path: string) (value: string) =
        check (not (RequestChecks.isBlank value)) (path + " must not be empty.")
        |> Result.map (fun () -> value)

    let private get root =
        StrictJson.decodeElement<SettingsWire.Get> root
        |> Result.map (fun wire -> SettingsRequest.Get wire.workdir)

    let private setDefaults root =
        result {
            let! wire = StrictJson.decodeElement<SettingsWire.Update> root
            let! expected = nonBlank "$.expected_version" wire.expected_version
            let! edits = ConfigurationSection.decode wire.values
            return SettingsRequest.Update(expected, edits)
        }

    let private capabilities root =
        result {
            let! wire = StrictJson.decodeElement<SettingsWire.Capabilities> root
            let query = defaultArg wire.query ""
            do! check (query.Length <= 256) "$.query is too long."
            let! size = RequestChecks.size "$.page_size" 30 100 wire.page_size
            let! session = nonBlank "$.session_id" wire.session_id

            return
                SettingsRequest.Capabilities
                    { session_id = session
                      query = query
                      cursor = wire.cursor
                      page_size = size }
        }

    let private reload root =
        StrictJson.decodeElement<SettingsWire.Reload> root
        |> Result.map (fun _ -> SettingsRequest.Reload)

    let decode (root: JsonElement) : Result<SettingsRequest, string> =
        StrictJson.decodeTaggedElement
            "operation"
            [ "get", get
              "update", setDefaults
              "reload", reload
              "capabilities", capabilities ]
            root

    let encode id request =
        let kind = "settings"
        let name = operation request |> SettingsOperation.name

        match request with
        | SettingsRequest.Get workdir ->
            HostJson.serialize (
                { kind = kind
                  id = id
                  operation = name
                  workdir = workdir }
                : SettingsWire.Get
            )
        | SettingsRequest.Update(version, edits) ->
            let values = Dictionary<string, JsonElement>(StringComparer.Ordinal)

            for section in edits do
                values.Add(ConfigurationSection.key section, ConfigurationSection.value section)

            HostJson.serialize (
                { kind = kind
                  id = id
                  operation = name
                  expected_version = version
                  values = HostJson.serializeToElement values }
                : SettingsWire.Update
            )
        | SettingsRequest.Reload ->
            HostJson.serialize (
                { kind = kind
                  id = id
                  operation = name }
                : SettingsWire.Reload
            )
        | SettingsRequest.Capabilities query ->
            HostJson.serialize (
                { kind = kind
                  id = id
                  operation = name
                  session_id = query.session_id
                  query = Some query.query
                  cursor = query.cursor
                  page_size = Some(int64 query.page_size) }
                : SettingsWire.Capabilities
            )

type ProviderSettings =
    { provider: string
      kind: ProviderKind
      model: string
      base_url: string
      key_env: string option
      auth_file: string option
      context_window: int64
      max_tokens: int64
      reasoning_effort: string option }

type ProjectSettings =
    { workdir: string
      provider: string
      model: string
      reasoning_effort: string option }

type ProviderReadiness =
    { credential_present: bool
      status: string }

type SettingsSnapshot =
    { version: string
      saved: ProviderSettings option
      config: ConfigDto
      provider_models: Map<string, string list>
      provider_readiness: Map<string, ProviderReadiness>
      preset_env_present: string list
      project: ProjectSettings option
      model_choices: string list
      reasoning_choices: string list
      restart_required: bool
      notices: string list option }

module internal SettingsSnapshot =
    let chatGptAuthPreset = "CHATGPT_AUTH_FILE"

    let noModelNotice =
        "No model is configured. Open /config to choose a provider and model."
