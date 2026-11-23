module Galatea.App.SettingsFixtures

open Galatea.App.Common
open System.Text.Json
open System.Text.Json.Nodes
open Galatea.Protocol

let defaults: SettingsSnapshot =
    let provider: ProviderSettings =
        { kind = Galatea.App.Common.ProviderKind.OpenAi
          model = "echo"
          base_url = "https://api.openai.com/v1"
          key_env = None
          auth_file = None
          context_window = 32_768L
          max_tokens = 4096L
          reasoning_effort = None }

    { version = "fixture-version"
      saved = Some provider
      effective = Some provider
      project = None
      model_choices = []
      reasoning_choices = []
      restart_required = false }

let unconfigured =
    { defaults with
        saved = None
        effective = None }

/// Construct complete display fixtures from explicit overrides.
/// Boundary-validation tests must call the production decoder directly.
let snapshot (overrides: JsonElement) =
    let root = HostJson.serializeToNode defaults |> Option.ofObj |> Option.get

    let rec merge (target: JsonObject) (value: JsonElement) =
        for field in value.EnumerateObject() do
            match target[field.Name], field.Value.ValueKind with
            | (:? JsonObject as nested), JsonValueKind.Object -> merge nested field.Value
            | _, JsonValueKind.Null -> target.Remove field.Name |> ignore
            | _ -> target[field.Name] <- JsonNode.Parse(field.Value.GetRawText())

    merge (root.AsObject()) overrides

    HostJson.decode<SettingsSnapshot> (JsonSerializer.SerializeToElement root)
    |> Result.defaultWith failwith

let json (overrides: string) =
    use document = JsonDocument.Parse overrides
    HostJson.serialize (snapshot document.RootElement)

/// Applies one decoded settings request the way the backend routes it.
let handle directory effective request =
    match request with
    | SettingsRequest.Get workdir -> ClientSettings.get directory effective workdir
    | SettingsRequest.SetDefaults(expectedVersion, edits) ->
        ClientSettings.setDefaults directory effective expectedVersion edits
    | SettingsRequest.Capabilities _ -> Error "Capabilities use the catalog handler."
