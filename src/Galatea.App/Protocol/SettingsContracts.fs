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
          workdir: JsonElement }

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
          query: JsonElement
          cursor: JsonElement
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
                Galatea.Runtime.StrictJson.decodeElement<SettingsWire.Values> values
                |> Result.mapError (RequestChecks.under "$.values")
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
        result {
            let! wire = Galatea.Runtime.StrictJson.decodeElement<SettingsWire.Get> root
            let! workdir = RequestChecks.optionalText "$.workdir" wire.workdir
            return SettingsRequest.Get workdir
        }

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

            let! query =
                RequestChecks.optionalText "$.query" wire.query
                |> Result.map (Option.defaultValue "")

            let! cursor = RequestChecks.optionalText "$.cursor" wire.cursor
            do! check (query.Length <= 256) "$.query is too long."
            let! size = RequestChecks.size "$.page_size" 30 100 wire.page_size
            let! session = version "$.session_id" wire.session_id

            return
                SettingsRequest.Capabilities
                    { session_id = session
                      query = query
                      cursor = cursor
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

module SettingsSnapshot =
    let decode (root: JsonElement) =
        try
            let fields names (value: JsonElement) =
                if value.ValueKind <> JsonValueKind.Object then
                    invalidOp "Settings data must be an object."

                WireJson.fields "settings" (Set.ofList names) value

                for name in names do
                    value.GetProperty(name: string) |> ignore

            let required value name =
                let text = WireJson.text value name

                if String.IsNullOrWhiteSpace text then
                    invalidOp (name + " must not be empty.")

                text

            let positive value name =
                let number =
                    WireJson.optionalInt64 value name
                    |> Option.defaultWith (fun () -> invalidOp (name + " is required."))

                if number < 1L then
                    invalidOp (name + " must be positive.")

                number

            let provider value =
                fields
                    [ "kind"
                      "model"
                      "base_url"
                      "key_env"
                      "auth_file"
                      "context_window"
                      "max_tokens"
                      "reasoning_effort" ]
                    value

                { kind = ProviderKind.ofKey (required value "kind")
                  model = required value "model"
                  base_url = WireJson.text value "base_url"
                  key_env = WireJson.optionalText value "key_env"
                  auth_file = WireJson.optionalText value "auth_file"
                  context_window = positive value "context_window"
                  max_tokens = positive value "max_tokens"
                  reasoning_effort = WireJson.optionalText value "reasoning_effort" }

            let strings name =
                let value = root.GetProperty(name: string)

                if value.ValueKind <> JsonValueKind.Array then
                    invalidOp (name + " must be an array.")

                value.EnumerateArray()
                |> Seq.map (fun item ->
                    if item.ValueKind <> JsonValueKind.String then
                        invalidOp (name + " must contain text.")

                    item.GetString() |> nonNull)
                |> Seq.toList

            fields
                [ "version"
                  "saved"
                  "effective"
                  "project"
                  "model_choices"
                  "reasoning_choices"
                  "reasoning_free_text"
                  "local"
                  "restart_required" ]
                root

            let project = root.GetProperty "project"

            let project =
                if project.ValueKind = JsonValueKind.Null then
                    None
                else
                    fields [ "workdir"; "model"; "reasoning_effort" ] project

                    Some
                        { workdir = required project "workdir"
                          model = required project "model"
                          reasoning_effort = WireJson.optionalText project "reasoning_effort" }

            let local = root.GetProperty "local"
            fields [ "saved_enabled"; "saved_root"; "effective_enabled"; "effective_root" ] local

            Ok
                { version = required root "version"
                  saved = provider (root.GetProperty "saved")
                  effective = provider (root.GetProperty "effective")
                  project = project
                  model_choices = strings "model_choices"
                  reasoning_choices = strings "reasoning_choices"
                  reasoning_free_text = (root.GetProperty "reasoning_free_text").GetBoolean()
                  local =
                    { saved_enabled = (local.GetProperty "saved_enabled").GetBoolean()
                      saved_root = WireJson.optionalText local "saved_root"
                      effective_enabled = (local.GetProperty "effective_enabled").GetBoolean()
                      effective_root = WireJson.optionalText local "effective_root" }
                  restart_required = (root.GetProperty "restart_required").GetBoolean() }
        with failure ->
            Error failure.Message
