namespace Galatea.Protocol

open System
open System.Text.Json
open System.Text.Json.Nodes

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

    let parse =
        function
        | "get" -> SettingsOperation.Get
        | "set_defaults" -> SettingsOperation.SetDefaults
        | "capabilities" -> SettingsOperation.Capabilities
        | _ -> invalidOp "Unknown settings operation."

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

module SettingEdit =
    let field =
        function
        | SettingEdit.Kind value -> "kind", JsonSerializer.SerializeToElement value
        | SettingEdit.Model value -> "model", JsonSerializer.SerializeToElement value
        | SettingEdit.BaseUrl value -> "base_url", JsonSerializer.SerializeToElement value
        | SettingEdit.KeyEnvironment value -> "key_env", JsonSerializer.SerializeToElement value
        | SettingEdit.AuthFile value -> "auth_file", JsonSerializer.SerializeToElement value
        | SettingEdit.ContextWindow value -> "context_window", JsonSerializer.SerializeToElement value
        | SettingEdit.MaxTokens value -> "max_tokens", JsonSerializer.SerializeToElement value
        | SettingEdit.ReasoningEffort value -> "reasoning_effort", JsonSerializer.SerializeToElement value
        | SettingEdit.LocalEnabled value -> "local.enabled", JsonSerializer.SerializeToElement value
        | SettingEdit.LocalRoot value -> "local.root", JsonSerializer.SerializeToElement value

    let ofJson (values: JsonElement) =
        if values.ValueKind <> JsonValueKind.Object then
            invalidOp "Settings values must be an object."

        WireJson.fields
            "settings value"
            (set
                [ "kind"
                  "model"
                  "base_url"
                  "key_env"
                  "auth_file"
                  "context_window"
                  "max_tokens"
                  "reasoning_effort"
                  "local.enabled"
                  "local.root" ])
            values

        let edits =
            values.EnumerateObject()
            |> Seq.map (fun item ->
                let optional parse =
                    if item.Value.ValueKind = JsonValueKind.Null then
                        None
                    else
                        Some(parse item.Value)

                let text (value: JsonElement) =
                    if value.ValueKind <> JsonValueKind.String then
                        invalidOp (item.Name + " must be text or null.")

                    value.GetString() |> nonNull

                let number (value: JsonElement) =
                    let mutable result = 0L

                    if value.ValueKind <> JsonValueKind.Number || not (value.TryGetInt64(&result)) then
                        invalidOp (item.Name + " must be an integer or null.")

                    result

                match item.Name with
                | "kind" -> SettingEdit.Kind(optional (text >> ProviderKind.ofKey))
                | "model" -> SettingEdit.Model(optional text)
                | "base_url" -> SettingEdit.BaseUrl(optional text)
                | "key_env" -> SettingEdit.KeyEnvironment(optional text)
                | "auth_file" -> SettingEdit.AuthFile(optional text)
                | "context_window" -> SettingEdit.ContextWindow(optional number)
                | "max_tokens" -> SettingEdit.MaxTokens(optional number)
                | "reasoning_effort" -> SettingEdit.ReasoningEffort(optional text)
                | "local.enabled" -> SettingEdit.LocalEnabled(optional (fun value -> value.GetBoolean()))
                | "local.root" -> SettingEdit.LocalRoot(optional text)
                | _ -> invalidOp "Unknown setting.")
            |> Seq.toList

        if edits.IsEmpty then
            invalidOp "No settings were supplied."

        edits

module SettingsRequest =
    let operation =
        function
        | SettingsRequest.Get _ -> SettingsOperation.Get
        | SettingsRequest.SetDefaults _ -> SettingsOperation.SetDefaults
        | SettingsRequest.Capabilities _ -> SettingsOperation.Capabilities

    let ofJson operation (root: JsonElement) =
        let fields names =
            WireJson.fields "settings request" (set ([ "kind"; "id"; "operation" ] @ names)) root

        let required name =
            let value = WireJson.text root name

            if String.IsNullOrWhiteSpace value then
                invalidOp (name + " must not be empty.")

            value

        match operation with
        | SettingsOperation.Get ->
            fields [ "workdir" ]
            SettingsRequest.Get(WireJson.optionalText root "workdir")
        | SettingsOperation.SetDefaults ->
            fields [ "expected_version"; "values" ]
            SettingsRequest.SetDefaults(required "expected_version", SettingEdit.ofJson (root.GetProperty "values"))
        | SettingsOperation.Capabilities ->
            fields [ "session_id"; "query"; "cursor"; "page_size" ]
            let query = WireJson.optionalText root "query" |> Option.defaultValue ""
            let size = WireJson.optionalInt64 root "page_size" |> Option.defaultValue 30L

            if query.Length > 256 then
                invalidOp "Capability search is too long."

            if size < 1L || size > 100L then
                invalidOp "Capability page size must be between 1 and 100."

            SettingsRequest.Capabilities
                { session_id = required "session_id"
                  query = query
                  cursor = WireJson.optionalText root "cursor"
                  page_size = int size }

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
                values.Add(name, JsonNode.Parse(value.GetRawText()))

            root["values"] <- values
        | SettingsRequest.Capabilities query ->
            root["session_id"] <- JsonValue.Create query.session_id
            root["query"] <- JsonValue.Create query.query
            root["page_size"] <- JsonValue.Create query.page_size
            optional "cursor" query.cursor

        JsonSerializer.SerializeToElement root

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
