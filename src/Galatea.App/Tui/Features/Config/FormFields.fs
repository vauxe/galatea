namespace Galatea.Tui

[<RequireQualifiedAccess>]
type SettingsCollection =
    | Providers
    | Mcp
    | Hooks

    member this.label =
        match this with
        | SettingsCollection.Providers -> "Providers"
        | SettingsCollection.Mcp -> "MCP mounts"
        | SettingsCollection.Hooks -> "Lifecycle hooks"

[<RequireQualifiedAccess>]
type SettingField =
    | Provider
    | Model
    | BaseUrl
    | KeyEnvironment
    | AuthFile
    | ContextWindow
    | MaxTokens
    | ReasoningEffort
    | Workdir
    | Tools

    member this.key =
        match this with
        | SettingField.Provider -> "provider"
        | SettingField.Model -> "model"
        | SettingField.BaseUrl -> "base_url"
        | SettingField.KeyEnvironment -> "key_env"
        | SettingField.AuthFile -> "auth_file"
        | SettingField.ContextWindow -> "context_window"
        | SettingField.MaxTokens -> "max_tokens"
        | SettingField.ReasoningEffort -> "reasoning_effort"
        | SettingField.Workdir -> "workdir"
        | SettingField.Tools -> "tools"

    member this.label =
        match this with
        | SettingField.Provider -> "Provider"
        | SettingField.Model -> "Model"
        | SettingField.BaseUrl -> "Base URL"
        | SettingField.KeyEnvironment -> "API key variable"
        | SettingField.AuthFile -> "Auth file"
        | SettingField.ContextWindow -> "Context window"
        | SettingField.MaxTokens -> "Max output tokens"
        | SettingField.ReasoningEffort -> "Reasoning effort"
        | SettingField.Workdir -> "Working directory"
        | SettingField.Tools -> "Allowed tools"

[<RequireQualifiedAccess>]
type AvatarSettingField =
    | Model
    | Display
    | Color

    member this.key =
        match this with
        | AvatarSettingField.Model -> "model"
        | AvatarSettingField.Display -> "display"
        | AvatarSettingField.Color -> "color"

    member this.label =
        match this with
        | AvatarSettingField.Model -> "Model"
        | AvatarSettingField.Display -> "Display"
        | AvatarSettingField.Color -> "Color"

[<RequireQualifiedAccess>]
type CompanionSettingField =
    | Character
    | Display
    | Color
    | Emotes

    member this.key =
        match this with
        | CompanionSettingField.Character -> "character"
        | CompanionSettingField.Display -> "display"
        | CompanionSettingField.Color -> "color"
        | CompanionSettingField.Emotes -> "emotes"

[<RequireQualifiedAccess>]
type CapabilityStatus =
    | Unavailable
    | Loading
    | Ready
    | Failed

    member this.label =
        match this with
        | CapabilityStatus.Unavailable -> "unavailable"
        | CapabilityStatus.Loading -> "loading"
        | CapabilityStatus.Ready -> "ready"
        | CapabilityStatus.Failed -> "failed"

[<RequireQualifiedAccess>]
type ProviderField =
    | Name
    | Kind
    | KeyEnvironment
    | KeyFile
    | BaseUrl
    | AuthFile


[<RequireQualifiedAccess>]
type ModelField =
    | Provider
    | Model
    | ReasoningEffort
    | ReasoningSummary
    | ContextWindow
    | MaxTokens


[<RequireQualifiedAccess>]
type MountField =
    | Prefix
    | Transport
    | Required
    | Command
    | Arguments
    | Environment
    | Url
    | Auth
    | AuthEnvironment
    | TokenFile


[<RequireQualifiedAccess>]
type HookField =
    | Command
    | Timeout
    | Matcher


[<RequireQualifiedAccess>]
type ProfileField =
    | Name
    | DisplayName
    | Provider
    | Model
    | ReasoningEffort
    | PermissionMode
    | RawPrompt
    | SystemPrompt


[<RequireQualifiedAccess>]
type ToolSelectionField =
    | Mode
    | Names


[<RequireQualifiedAccess>]
type ConfigFieldId =
    | Provider of ProviderField
    | Model of ModelField
    | Mount of MountField
    | Hook of HookField
    | Profile of ProfileField
    | ProfileTools of ToolSelectionField
    | Rules of RuleGroup
    | ShellPassEnv
    | Instructions
    | SessionEffort
    | TokenBudget

    member this.key =
        match this with
        | ConfigFieldId.Provider ProviderField.Name -> "provider:name"
        | ConfigFieldId.Provider ProviderField.Kind -> "provider:kind"
        | ConfigFieldId.Provider ProviderField.KeyEnvironment -> "provider:key-env"
        | ConfigFieldId.Provider ProviderField.KeyFile -> "provider:key-file"
        | ConfigFieldId.Provider ProviderField.BaseUrl -> "provider:base-url"
        | ConfigFieldId.Provider ProviderField.AuthFile -> "provider:auth-file"
        | ConfigFieldId.Model ModelField.Provider -> "model:provider"
        | ConfigFieldId.Model ModelField.Model -> "model:model"
        | ConfigFieldId.Model ModelField.ReasoningEffort -> "model:reasoning-effort"
        | ConfigFieldId.Model ModelField.ReasoningSummary -> "model:reasoning-summary"
        | ConfigFieldId.Model ModelField.ContextWindow -> "model:context-window"
        | ConfigFieldId.Model ModelField.MaxTokens -> "model:max-tokens"
        | ConfigFieldId.Mount MountField.Prefix -> "mount:prefix"
        | ConfigFieldId.Mount MountField.Transport -> "mount:transport"
        | ConfigFieldId.Mount MountField.Required -> "mount:required"
        | ConfigFieldId.Mount MountField.Command -> "mount:command"
        | ConfigFieldId.Mount MountField.Arguments -> "mount:args"
        | ConfigFieldId.Mount MountField.Environment -> "mount:env"
        | ConfigFieldId.Mount MountField.Url -> "mount:url"
        | ConfigFieldId.Mount MountField.Auth -> "mount:auth"
        | ConfigFieldId.Mount MountField.AuthEnvironment -> "mount:auth-env"
        | ConfigFieldId.Mount MountField.TokenFile -> "mount:token-file"
        | ConfigFieldId.Hook HookField.Command -> "hook:command"
        | ConfigFieldId.Hook HookField.Timeout -> "hook:timeout"
        | ConfigFieldId.Hook HookField.Matcher -> "hook:matcher"
        | ConfigFieldId.Profile ProfileField.Name -> "profile:name"
        | ConfigFieldId.Profile ProfileField.DisplayName -> "profile:display-name"
        | ConfigFieldId.Profile ProfileField.Provider -> "profile:provider"
        | ConfigFieldId.Profile ProfileField.Model -> "profile:model"
        | ConfigFieldId.Profile ProfileField.ReasoningEffort -> "profile:reasoning-effort"
        | ConfigFieldId.Profile ProfileField.PermissionMode -> "profile:permission-mode"
        | ConfigFieldId.Profile ProfileField.RawPrompt -> "profile:raw-prompt"
        | ConfigFieldId.Profile ProfileField.SystemPrompt -> "profile:system-prompt"
        | ConfigFieldId.ProfileTools ToolSelectionField.Mode -> "profile:tools-mode"
        | ConfigFieldId.ProfileTools ToolSelectionField.Names -> "profile:tools"
        | ConfigFieldId.Rules group -> "rules:" + group.key
        | ConfigFieldId.ShellPassEnv -> "shell-pass-env"
        | ConfigFieldId.SessionEffort -> "session-effort"
        | ConfigFieldId.TokenBudget -> "token-budget"
        | ConfigFieldId.Instructions -> "instructions"

[<RequireQualifiedAccess>]
type SettingsRowId =
    | Setup
    | Providers
    | Mcp
    | Hooks
    | PermissionRules
    | AllowUnsandboxed
    | ClassifierModel
    | ShellPassEnv
    | SessionPermissionMode
    | SessionProfile
    | SessionRawPrompt
    | SessionInstructions


    member this.key =
        match this with
        | SettingsRowId.Setup -> "setup"
        | SettingsRowId.Providers -> "providers"
        | SettingsRowId.Mcp -> "mcp"
        | SettingsRowId.Hooks -> "hooks"
        | SettingsRowId.PermissionRules -> "permission-rules"
        | SettingsRowId.AllowUnsandboxed -> "allow-unsandboxed"
        | SettingsRowId.ClassifierModel -> "classifier-model"
        | SettingsRowId.ShellPassEnv -> "shell-pass-env"
        | SettingsRowId.SessionPermissionMode -> "session-permission-mode"
        | SettingsRowId.SessionProfile -> "session-profile"
        | SettingsRowId.SessionRawPrompt -> "session-raw-prompt"
        | SettingsRowId.SessionInstructions -> "session-instructions"

[<RequireQualifiedAccess>]
type FormField =
    | Default of SettingField
    | Session of SettingField
    | Avatar of AvatarSettingField
    | Notifications
    | Theme
    | BackdropDim
    | Companion of CompanionSettingField
    | CapabilityQuery
    | CustomModel
    | Detail of ConfigFieldId
    | Group of GroupField
    | SettingsRow of SettingsRowId
    | ProfileDirectory of name: string
    | TokenBudget

    | ModelFilter
    | SettingsFilter
    | HubQuery
    | PathFilter
    | ProfileFilter

    member this.key =
        match this with
        | FormField.Default field -> "default:" + field.key
        | FormField.Session field -> "session:" + field.key
        | FormField.Avatar field -> "avatar:" + field.key
        | FormField.Theme -> "theme"
        | FormField.Notifications -> "notifications"
        | FormField.BackdropDim -> "backdrop-dim"
        | FormField.Companion field -> "companion:" + field.key
        | FormField.CapabilityQuery -> "capability-query"
        | FormField.CustomModel -> "custom-model"
        | FormField.Detail field -> "detail:" + field.key
        | FormField.Group field -> "detail:" + field.key
        | FormField.SettingsRow row -> "settings-row:" + row.key
        | FormField.ProfileDirectory name -> "profile-directory:" + name
        | FormField.TokenBudget -> "budget"
        | FormField.ModelFilter -> "model-filter"
        | FormField.SettingsFilter -> "settings-filter"
        | FormField.HubQuery -> "hub-query"
        | FormField.PathFilter -> "path-filter"
        | FormField.ProfileFilter -> "profile-filter"

    member this.searchLike =
        match this with
        | FormField.CapabilityQuery
        | FormField.ModelFilter
        | FormField.SettingsFilter
        | FormField.HubQuery
        | FormField.ProfileFilter
        | FormField.PathFilter -> true
        | _ -> false
