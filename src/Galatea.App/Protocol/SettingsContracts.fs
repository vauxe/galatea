namespace Galatea.Protocol

open System
open System.Text.Json
open System.Text.Json.Nodes
open Galatea.App.ResultWorkflow

[<RequireQualifiedAccess>]
type SettingsOperation =
    | Get
    | SetDefaults
    | Capabilities

module SettingsOperation =
    let name =
        function
        | SettingsOperation.Get -> "get"
        | SettingsOperation.SetDefaults -> "set_defaults"
        | SettingsOperation.Capabilities -> "capabilities"

/// Each edit carries the value type accepted by its configuration field.
/// None removes the saved field and restores its configured default.
[<RequireQualifiedAccess>]
type SettingEdit =
    | Kind of ProviderKind option
    | Model of string option
    | BaseUrl of string option
    | KeyEnvironment of string option
    | AuthFile of string option
    | ContextWindow of int64 option
    | MaxTokens of int64 option
    | ReasoningEffort of string option
    | LocalEnabled of bool option
    | LocalRoot of string option

type CapabilityQuery =
    { session_id: string
      query: string
      cursor: string option
      page_size: int }

[<RequireQualifiedAccess>]
type SettingsRequest =
    | Get of workdir: string option
    | SetDefaults of expectedVersion: string * edits: SettingEdit list
    | Capabilities of CapabilityQuery

/// Shapes of the `settings` requests. Field names are the JSON member names.
/// `values` members are `JsonElement` so that null (restore the default) differs from a value.
module SettingsWire =
    type Get =
        { kind: string
          id: string
          operation: string
          workdir: string option }

    type SetDefaults =
        { kind: string
          id: string
          operation: string
          expected_version: string
          values: JsonElement }

    type Capabilities =
        { kind: string
          id: string
          operation: string
          session_id: string
          query: string option
          cursor: string option
          page_size: int64 option }

    type Values =
        { kind: JsonElement
          model: JsonElement
          base_url: JsonElement
          key_env: JsonElement
          auth_file: JsonElement
          context_window: JsonElement
          max_tokens: JsonElement
          reasoning_effort: JsonElement
          ``local.enabled``: JsonElement
          ``local.root``: JsonElement }

module SettingEdit =
    let field =
        function
        | SettingEdit.Kind value -> "kind", JsonSerializer.SerializeToNode value
        | SettingEdit.Model value -> "model", JsonSerializer.SerializeToNode value
        | SettingEdit.BaseUrl value -> "base_url", JsonSerializer.SerializeToNode value
        | SettingEdit.KeyEnvironment value -> "key_env", JsonSerializer.SerializeToNode value
        | SettingEdit.AuthFile value -> "auth_file", JsonSerializer.SerializeToNode value
        | SettingEdit.ContextWindow value -> "context_window", JsonSerializer.SerializeToNode value
        | SettingEdit.MaxTokens value -> "max_tokens", JsonSerializer.SerializeToNode value
        | SettingEdit.ReasoningEffort value -> "reasoning_effort", JsonSerializer.SerializeToNode value
        | SettingEdit.LocalEnabled value -> "local.enabled", JsonSerializer.SerializeToNode value
        | SettingEdit.LocalRoot value -> "local.root", JsonSerializer.SerializeToNode value

    let private edit (item: JsonProperty) =
        let path = "$.values." + item.Name

        let nullable parse =
            if item.Value.ValueKind = JsonValueKind.Null then
                Ok None
            else
                parse item.Value |> Result.map Some

        let text (value: JsonElement) =
            if value.ValueKind = JsonValueKind.String then
                RequestChecks.tryText value |> ofOption (path + " must be valid text.")
            else
                Error(path + " must be text or null.")

        let number (value: JsonElement) =
            match value.ValueKind with
            | JsonValueKind.Number ->
                match value.TryGetInt64() with
                | true, number -> Ok number
                | _ -> Error(path + " must be an integer or null.")
            | _ -> Error(path + " must be an integer or null.")

        let flag (value: JsonElement) =
            match value.ValueKind with
            | JsonValueKind.True -> Ok true
            | JsonValueKind.False -> Ok false
            | _ -> Error(path + " must be a boolean or null.")

        let kind value =
            text value
            |> Result.bind (fun key ->
                ProviderKind.tryParse key
                |> Result.mapError (fun _ -> path + " must be a known model dialect."))

        match item.Name with
        | "kind" -> nullable kind |> Result.map SettingEdit.Kind
        | "model" -> nullable text |> Result.map SettingEdit.Model
        | "base_url" -> nullable text |> Result.map SettingEdit.BaseUrl
        | "key_env" -> nullable text |> Result.map SettingEdit.KeyEnvironment
        | "auth_file" -> nullable text |> Result.map SettingEdit.AuthFile
        | "context_window" -> nullable number |> Result.map SettingEdit.ContextWindow
        | "max_tokens" -> nullable number |> Result.map SettingEdit.MaxTokens
        | "reasoning_effort" -> nullable text |> Result.map SettingEdit.ReasoningEffort
        | "local.enabled" -> nullable flag |> Result.map SettingEdit.LocalEnabled
        | _ -> nullable text |> Result.map SettingEdit.LocalRoot

    /// Decodes the `values` object. Edits keep the order in which the document wrote them.
    let decode (values: JsonElement) : Result<SettingEdit list, string> =
        result {
            do! check (values.ValueKind = JsonValueKind.Object) "$.values must be an object."

            do!
                Galatea.Runtime.StrictJson.decodeMember<SettingsWire.Values> "$.values" values
                |> Result.map ignore

            let! edits = values.EnumerateObject() |> Seq.toList |> traverse edit
            do! check (not edits.IsEmpty) "$.values must contain at least one setting."
            return edits
        }

module SettingsRequest =
    let operation =
        function
        | SettingsRequest.Get _ -> SettingsOperation.Get
        | SettingsRequest.SetDefaults _ -> SettingsOperation.SetDefaults
        | SettingsRequest.Capabilities _ -> SettingsOperation.Capabilities

    let private version (path: string) (value: string) =
        check (not (RequestChecks.isBlank value)) (path + " must not be empty.")
        |> Result.map (fun () -> value)

    let private get root =
        Galatea.Runtime.StrictJson.decodeElement<SettingsWire.Get> root
        |> Result.map (fun wire -> SettingsRequest.Get wire.workdir)

    let private setDefaults root =
        result {
            let! wire = Galatea.Runtime.StrictJson.decodeElement<SettingsWire.SetDefaults> root
            let! expected = version "$.expected_version" wire.expected_version
            let! edits = SettingEdit.decode wire.values
            return SettingsRequest.SetDefaults(expected, edits)
        }

    let private capabilities root =
        result {
            let! wire = Galatea.Runtime.StrictJson.decodeElement<SettingsWire.Capabilities> root

            let query = defaultArg wire.query ""
            do! check (query.Length <= 256) "$.query is too long."
            let! size = RequestChecks.size "$.page_size" 30 100 wire.page_size
            let! session = version "$.session_id" wire.session_id

            return
                SettingsRequest.Capabilities
                    { session_id = session
                      query = query
                      cursor = wire.cursor
                      page_size = size }
        }

    let decode (root: JsonElement) : Result<SettingsRequest, string> =
        Galatea.Runtime.StrictJson.decodeTaggedElement
            "operation"
            [ "get", get; "set_defaults", setDefaults; "capabilities", capabilities ]
            root

    let toJson id request =
        let root = JsonObject()
        root["kind"] <- JsonValue.Create "settings"
        root["id"] <- JsonValue.Create(id: string)

        let optional (name: string) value =
            value
            |> Option.iter (fun (value: string) -> root[name] <- JsonValue.Create value)

        root["operation"] <- JsonValue.Create(operation request |> SettingsOperation.name)

        match request with
        | SettingsRequest.Get workdir -> optional "workdir" workdir
        | SettingsRequest.SetDefaults(version, edits) ->
            root["expected_version"] <- JsonValue.Create version
            let values = JsonObject()

            for edit in edits do
                let name, value = SettingEdit.field edit
                values.Add(name, value)

            root["values"] <- values
        | SettingsRequest.Capabilities query ->
            root["session_id"] <- JsonValue.Create query.session_id
            root["query"] <- JsonValue.Create query.query
            root["page_size"] <- JsonValue.Create query.page_size
            optional "cursor" query.cursor

        root

type ProviderSettings =
    { kind: ProviderKind
      model: string
      base_url: string
      key_env: string option
      auth_file: string option
      context_window: int64
      max_tokens: int64
      reasoning_effort: string option }

type ProjectSettings =
    { workdir: string
      model: string
      reasoning_effort: string option }

type LocalSettings =
    { saved_enabled: bool
      saved_root: string option
      effective_enabled: bool
      effective_root: string option }

type SettingsSnapshot =
    { version: string
      saved: ProviderSettings
      effective: ProviderSettings
      project: ProjectSettings option
      model_choices: string list
      reasoning_choices: string list
      reasoning_free_text: bool
      local: LocalSettings
      restart_required: bool }

/// Shape of a settings reply. Field names are the JSON member names.
/// A `JsonElement` member is written even when it has no value, so it must be present and may be null.
module SettingsReplyWire =
    type Provider =
        { kind: string
          model: string
          base_url: string
          key_env: JsonElement
          auth_file: JsonElement
          context_window: int64
          max_tokens: int64
          reasoning_effort: JsonElement }

    type Project =
        { workdir: string
          model: string
          reasoning_effort: JsonElement }

    type Local =
        { saved_enabled: bool
          saved_root: JsonElement
          effective_enabled: bool
          effective_root: JsonElement }

    type Snapshot =
        { version: string
          saved: Provider
          effective: Provider
          project: JsonElement
          model_choices: string list
          reasoning_choices: string list
          reasoning_free_text: bool
          local: Local
          restart_required: bool }

module SettingsSnapshot =
    open ReplyChecks

    let private positive (path: string) (name: string) (value: int64) =
        check (value >= 1L) (at path name + " must be positive.")
        |> Result.map (fun () -> value)

    let private provider (path: string) (wire: SettingsReplyWire.Provider) : Result<ProviderSettings, string> =
        result {
            let! kind =
                ProviderKind.tryParse wire.kind
                |> Result.mapError (fun _ -> at path "kind" + " is not a known model dialect.")

            let! model = nonBlank path "model" wire.model
            let! keyEnv = nullable<string> path "key_env" wire.key_env
            let! authFile = nullable<string> path "auth_file" wire.auth_file
            let! contextWindow = positive path "context_window" wire.context_window
            let! maxTokens = positive path "max_tokens" wire.max_tokens
            let! effort = nullable<string> path "reasoning_effort" wire.reasoning_effort

            return
                { kind = kind
                  model = model
                  base_url = wire.base_url
                  key_env = keyEnv
                  auth_file = authFile
                  context_window = contextWindow
                  max_tokens = maxTokens
                  reasoning_effort = effort }
        }

    let private project (wire: SettingsReplyWire.Snapshot) : Result<ProjectSettings option, string> =
        result {
            match! nullable<SettingsReplyWire.Project> "$" "project" wire.project with
            | None -> return None
            | Some project ->
                let! workdir = nonBlank "$.project" "workdir" project.workdir
                let! model = nonBlank "$.project" "model" project.model
                let! effort = nullable<string> "$.project" "reasoning_effort" project.reasoning_effort

                return
                    Some
                        { workdir = workdir
                          model = model
                          reasoning_effort = effort }
        }

    let private local (wire: SettingsReplyWire.Local) : Result<LocalSettings, string> =
        result {
            let! savedRoot = nullable<string> "$.local" "saved_root" wire.saved_root
            let! effectiveRoot = nullable<string> "$.local" "effective_root" wire.effective_root

            return
                { saved_enabled = wire.saved_enabled
                  saved_root = savedRoot
                  effective_enabled = wire.effective_enabled
                  effective_root = effectiveRoot }
        }

    let private snapshot (wire: SettingsReplyWire.Snapshot) : Result<SettingsSnapshot, string> =
        result {
            let! version = nonBlank "$" "version" wire.version
            let! saved = provider "$.saved" wire.saved
            let! effective = provider "$.effective" wire.effective
            let! project = project wire
            let! local = local wire.local

            return
                { version = version
                  saved = saved
                  effective = effective
                  project = project
                  model_choices = wire.model_choices
                  reasoning_choices = wire.reasoning_choices
                  reasoning_free_text = wire.reasoning_free_text
                  local = local
                  restart_required = wire.restart_required }
        }

    /// Decodes a settings reply. Error paths start at `$`.
    let decode (root: JsonElement) : Result<SettingsSnapshot, string> =
        wire<SettingsReplyWire.Snapshot> "$" root |> Result.bind snapshot
