module Galatea.App.SettingsFixtures

open System.Text.Json
open System.Text.Json.Nodes
open Galatea.Protocol

let defaults: SettingsSnapshot =
    let provider: ProviderSettings =
        { kind = ProviderKind.Stub
          model = "echo"
          base_url = ""
          key_env = None
          auth_file = None
          context_window = 32_768L
          max_tokens = 4096L
          reasoning_effort = None }

    { version = "fixture-version"
      saved = provider
      effective = provider
      project = None
      model_choices = []
      reasoning_choices = []
      reasoning_free_text = true
      local =
        { saved_enabled = true
          saved_root = None
          effective_enabled = true
          effective_root = None }
      restart_required = false }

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

    SettingsSnapshot.decode (JsonSerializer.SerializeToElement root)
    |> Result.defaultWith failwith

let json (overrides: string) =
    use document = JsonDocument.Parse overrides
    JsonSerializer.Serialize(snapshot document.RootElement)
