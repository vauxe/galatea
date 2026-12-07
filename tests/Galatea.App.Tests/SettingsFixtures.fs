module Galatea.App.SettingsFixtures

open Galatea.App.Common
open System.Text.Json
open System.Text.Json.Nodes
open Galatea.Protocol
open Galatea.Tui

let provider kind endpoint keyEnv keyFile authFile =
    ProviderDto.ofFields kind endpoint keyEnv keyFile authFile
    |> Result.defaultWith failwith

let changeProvider (original: ProviderDto) kind endpoint keyEnv keyFile authFile =
    provider
        (defaultArg kind original.kind)
        (defaultArg endpoint original.base_url)
        (defaultArg keyEnv original.key_env)
        (defaultArg keyFile original.key_file)
        (defaultArg authFile original.auth_file)

let availableModel slug name levels defaultLevel : AvailableModel =
    {
        slug = slug
        display_name = name
        reasoning_levels = levels
        default_reasoning_level = defaultLevel
        context_window = None
    }

let defaults: SettingsSnapshot =
    let provider: ProviderSettings =
        {
            provider = "openai"
            connection =
                ProviderConnection.ApiKey(
                    ApiKeyDialect.OpenAi,
                    ProviderKind.OpenAi.defaultBaseUrl,
                    CredentialSource.Environment "OPENAI_API_KEY"
                )
            model = "echo"
            context_window = 32_768L
            max_tokens = 4096L
            reasoning_effort = None
            reasoning_summary = None
        }

    let config =
        (Config.parse
            """{"providers":{"openai":{"kind":"openai","key_env":"OPENAI_API_KEY"}},"model":{"provider":"openai","model":"echo","context_window":32768,"max_tokens":4096}}"""
         |> Result.defaultWith failwith)
            .document

    {
        version = "fixture-version"
        saved = Some provider
        config = config
        provider_models = Map.empty
        provider_readiness = Map.empty
        default_chatgpt = None
        preset_env_present = []
        project = None
        model_choices = []
        reasoning_choices = []
        restart_required = false
        notices = None
    }

let unconfigured =
    { defaults with
        saved = None
        config =
            { defaults.config with
                providers = None
                model = None
            }
    }

/// Construct complete display fixtures from explicit overrides.
/// Boundary-validation tests must call the production decoder directly.
let snapshot (overrides: JsonElement) =
    let root = TestJson.node defaults |> Option.ofObj |> Option.get

    let rec merge (target: JsonObject) (value: JsonElement) =
        for field in value.EnumerateObject() do
            match target[field.Name], field.Value.ValueKind with
            | (:? JsonObject as nested), JsonValueKind.Object -> merge nested field.Value
            | _, JsonValueKind.Null -> target.Remove field.Name |> ignore
            | _ -> target[field.Name] <- JsonNode.Parse(field.Value.GetRawText())

    merge (root.AsObject()) overrides

    let snapshot =
        (TestJson.decode ProtocolCodecs.settingsSnapshot) (TestJson.element root)
        |> Result.defaultWith failwith

    let model =
        snapshot.saved
        |> Option.map (fun provider ->
            {
                provider = provider.provider
                model = provider.model
                max_tokens = Some provider.max_tokens
                context_window = Some provider.context_window
                reasoning_effort = provider.reasoning_effort
                reasoning_summary = provider.reasoning_summary
            })

    { snapshot with
        config = { snapshot.config with model = model }
        provider_models =
            match model with
            | Some model -> Map.ofList [ model.provider, snapshot.model_choices ]
            | None -> Map.empty
    }

let json (overrides: string) =
    use document = JsonDocument.Parse overrides
    TestJson.text (snapshot document.RootElement)

let internal update (snapshot: SettingsSnapshot) sections =
    SettingsRequest.Update(snapshot.version, sections)

let handle directory startup request =
    let state = ClientSettings.State(directory, startup)

    match request with
    | SettingsRequest.Get workdir -> state.Get(workdir, [])
    | SettingsRequest.Update(expectedVersion, sections) ->
        state.Update(expectedVersion, sections, []) |> Result.mapError _.text
    | SettingsRequest.Reload -> state.Get(None, [])
    | SettingsRequest.Capabilities _ -> Error "Capabilities use the catalog handler."
    | SettingsRequest.AvailableModels _ -> Error "Available models use the async handler."
