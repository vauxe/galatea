namespace Galatea.Tui

[<Struct>]
type PanelId = PanelId of int64

[<RequireQualifiedAccess>]
type ActiveSurface =
    | Session of key: string
    | Channel of channelId: string

    member this.target =
        match this with
        | ActiveSurface.Session key
        | ActiveSurface.Channel key -> key

[<RequireQualifiedAccess>]
type RuleGroup =
    | Allow
    | Ask
    | Deny

    member this.key =
        match this with
        | RuleGroup.Allow -> "allow"
        | RuleGroup.Ask -> "ask"
        | RuleGroup.Deny -> "deny"

[<RequireQualifiedAccess>]
type HookGroup =
    | PreToolUse
    | PostToolUse
    | Stop

    member this.key =
        match this with
        | HookGroup.PreToolUse -> "pre_tool_use"
        | HookGroup.PostToolUse -> "post_tool_use"
        | HookGroup.Stop -> "stop"

[<RequireQualifiedAccess>]
type ChannelMemberSource =
    | Human
    | Session
    | Profile

    member this.key =
        match this with
        | ChannelMemberSource.Human -> "Human"
        | ChannelMemberSource.Session -> "Session"
        | ChannelMemberSource.Profile -> "Profile"

/// Closed page identity. Keys are emitted only for terminal controls and display.
[<RequireQualifiedAccess>]
type PanelKind =
    | QuickSetup
    | Settings
    | SettingsDetail
    | Profiles
    | Channels
    | ChannelDetail
    | ProfileDetail
    | ModelPicker
    | ChoicePicker
    | BackdropDim
    | PathPicker
    | Reference
    | Sessions
    | Search
    | Status
    | Context
    | Question
    | Tools
    | Call
    | Item
    | Diagnostics
    | Btw
    | Help
    | Notice
    | Rename
    | Close
    | Leave
    | Rewind

    member this.key =
        match this with
        | PanelKind.QuickSetup -> "quick-setup"
        | PanelKind.Settings -> "settings"
        | PanelKind.SettingsDetail -> "settings-detail"
        | PanelKind.Profiles -> "profiles"
        | PanelKind.Channels -> "channels"
        | PanelKind.ChannelDetail -> "channel-detail"
        | PanelKind.ProfileDetail -> "profile-detail"
        | PanelKind.ModelPicker -> "model-picker"
        | PanelKind.ChoicePicker -> "choice-picker"
        | PanelKind.BackdropDim -> "backdrop-dim"
        | PanelKind.PathPicker -> "path-picker"
        | PanelKind.Reference -> "reference"
        | PanelKind.Sessions -> "sessions"
        | PanelKind.Search -> "search"
        | PanelKind.Status -> "status"
        | PanelKind.Context -> "context"
        | PanelKind.Question -> "question"
        | PanelKind.Tools -> "tools"
        | PanelKind.Call -> "call"
        | PanelKind.Item -> "item"
        | PanelKind.Diagnostics -> "diagnostics"
        | PanelKind.Btw -> "btw"
        | PanelKind.Help -> "help"
        | PanelKind.Notice -> "notice"
        | PanelKind.Rename -> "rename"
        | PanelKind.Close -> "close"
        | PanelKind.Leave -> "leave"
        | PanelKind.Rewind -> "rewind"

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
type PanelListSlot =
    | Main
    | Parts
    | Links
    | BlockedCalls
    | SettingsFields
    | Capabilities
    | Completion

    member this.key =
        match this with
        | PanelListSlot.Main -> ""
        | PanelListSlot.Parts -> "parts"
        | PanelListSlot.Links -> "links"
        | PanelListSlot.BlockedCalls -> "blocked-calls"
        | PanelListSlot.SettingsFields -> "settings-fields"
        | PanelListSlot.Capabilities -> "capabilities"
        | PanelListSlot.Completion -> "completion"

type PanelListKey =
    { panel: PanelKind
      slot: PanelListSlot }

    member this.terminalKey =
        if this.slot = PanelListSlot.Completion then
            this.panel.key + ":completion"
        elif this.slot = PanelListSlot.Main then
            this.panel.key + ":list"
        else
            this.panel.key + ":list:" + this.slot.key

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
type AdmissionState =
    | Unknown
    | NotSent
    | Refused

    member this.label =
        match this with
        | AdmissionState.Unknown -> "unconfirmed"
        | AdmissionState.NotSent -> "not sent"
        | AdmissionState.Refused -> "refused"

[<RequireQualifiedAccess>]
type ProviderField =
    | Name
    | Kind
    | KeyEnvironment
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
type ChannelField =
    | Title
    | Ttl
    | Archived


[<RequireQualifiedAccess>]
type ChannelMemberField =
    | Handle
    | Session
    | Profile
    | Workdir
    | Provider
    | Model
    | Effort


[<RequireQualifiedAccess>]
type DetailFieldId =
    | Provider of ProviderField
    | Model of ModelField
    | Mount of MountField
    | Hook of HookField
    | Profile of ProfileField
    | ProfileTools of ToolSelectionField
    | Channel of ChannelField
    | ChannelMember of ChannelMemberField
    | Rules of RuleGroup
    | ShellPassEnv
    | Instructions
    | TokenBudget

    member this.key =
        match this with
        | DetailFieldId.Provider ProviderField.Name -> "provider:name"
        | DetailFieldId.Provider ProviderField.Kind -> "provider:kind"
        | DetailFieldId.Provider ProviderField.KeyEnvironment -> "provider:key-env"
        | DetailFieldId.Provider ProviderField.BaseUrl -> "provider:base-url"
        | DetailFieldId.Provider ProviderField.AuthFile -> "provider:auth-file"
        | DetailFieldId.Model ModelField.Provider -> "model:provider"
        | DetailFieldId.Model ModelField.Model -> "model:model"
        | DetailFieldId.Model ModelField.ReasoningEffort -> "model:reasoning-effort"
        | DetailFieldId.Model ModelField.ReasoningSummary -> "model:reasoning-summary"
        | DetailFieldId.Model ModelField.ContextWindow -> "model:context-window"
        | DetailFieldId.Model ModelField.MaxTokens -> "model:max-tokens"
        | DetailFieldId.Mount MountField.Prefix -> "mount:prefix"
        | DetailFieldId.Mount MountField.Transport -> "mount:transport"
        | DetailFieldId.Mount MountField.Required -> "mount:required"
        | DetailFieldId.Mount MountField.Command -> "mount:command"
        | DetailFieldId.Mount MountField.Arguments -> "mount:args"
        | DetailFieldId.Mount MountField.Environment -> "mount:env"
        | DetailFieldId.Mount MountField.Url -> "mount:url"
        | DetailFieldId.Mount MountField.Auth -> "mount:auth"
        | DetailFieldId.Mount MountField.AuthEnvironment -> "mount:auth-env"
        | DetailFieldId.Mount MountField.TokenFile -> "mount:token-file"
        | DetailFieldId.Hook HookField.Command -> "hook:command"
        | DetailFieldId.Hook HookField.Timeout -> "hook:timeout"
        | DetailFieldId.Hook HookField.Matcher -> "hook:matcher"
        | DetailFieldId.Profile ProfileField.Name -> "profile:name"
        | DetailFieldId.Profile ProfileField.DisplayName -> "profile:display-name"
        | DetailFieldId.Profile ProfileField.Provider -> "profile:provider"
        | DetailFieldId.Profile ProfileField.Model -> "profile:model"
        | DetailFieldId.Profile ProfileField.ReasoningEffort -> "profile:reasoning-effort"
        | DetailFieldId.Profile ProfileField.PermissionMode -> "profile:permission-mode"
        | DetailFieldId.Profile ProfileField.RawPrompt -> "profile:raw-prompt"
        | DetailFieldId.Profile ProfileField.SystemPrompt -> "profile:system-prompt"
        | DetailFieldId.Channel ChannelField.Title -> "channel:title"
        | DetailFieldId.Channel ChannelField.Ttl -> "channel:ttl"
        | DetailFieldId.Channel ChannelField.Archived -> "channel:archived"
        | DetailFieldId.ChannelMember ChannelMemberField.Handle -> "channel-member:handle"
        | DetailFieldId.ChannelMember ChannelMemberField.Session -> "channel-member:session"
        | DetailFieldId.ChannelMember ChannelMemberField.Profile -> "channel-member:profile"
        | DetailFieldId.ChannelMember ChannelMemberField.Workdir -> "channel-member:workdir"
        | DetailFieldId.ChannelMember ChannelMemberField.Provider -> "channel-member:provider"
        | DetailFieldId.ChannelMember ChannelMemberField.Model -> "channel-member:model"
        | DetailFieldId.ChannelMember ChannelMemberField.Effort -> "channel-member:effort"
        | DetailFieldId.ProfileTools ToolSelectionField.Mode -> "profile:tools-mode"
        | DetailFieldId.ProfileTools ToolSelectionField.Names -> "profile:tools"
        | DetailFieldId.Rules group -> "rules:" + group.key
        | DetailFieldId.ShellPassEnv -> "shell-pass-env"
        | DetailFieldId.TokenBudget -> "token-budget"
        | DetailFieldId.Instructions -> "instructions"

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
type PanelField =
    | QuestionAnswer of question: string
    | Default of SettingField
    | Session of SettingField
    | Avatar of AvatarSettingField
    | Notifications
    | BackdropDim
    | Companion of CompanionSettingField
    | CapabilityQuery
    | CustomModel
    | SessionTitle
    | Detail of DetailFieldId
    | SettingsRow of SettingsRowId
    | ProfileDirectory of name: string
    | TokenBudget

    | Query
    | SettingsFilter
    | SessionQuery
    | PathFilter
    | ProfileFilter
    | ChannelFilter

    member this.key =
        match this with
        | PanelField.QuestionAnswer id -> "answer:" + id
        | PanelField.Default field -> "default:" + field.key
        | PanelField.Session field -> "session:" + field.key
        | PanelField.Avatar field -> "avatar:" + field.key
        | PanelField.Notifications -> "notifications"
        | PanelField.BackdropDim -> "backdrop-dim"
        | PanelField.Companion field -> "companion:" + field.key
        | PanelField.CapabilityQuery -> "capability-query"
        | PanelField.CustomModel -> "custom-model"
        | PanelField.SessionTitle -> "title"
        | PanelField.Detail field -> "detail:" + field.key
        | PanelField.SettingsRow row -> "settings-row:" + row.key
        | PanelField.ProfileDirectory name -> "profile-directory:" + name
        | PanelField.TokenBudget -> "budget"
        | PanelField.Query -> "query"
        | PanelField.SettingsFilter -> "settings-filter"
        | PanelField.SessionQuery -> "session-query"
        | PanelField.PathFilter -> "path-filter"
        | PanelField.ProfileFilter -> "profile-filter"
        | PanelField.ChannelFilter -> "channel-filter"

    member this.searchLike =
        match this with
        | PanelField.Query
        | PanelField.CapabilityQuery
        | PanelField.SettingsFilter
        | PanelField.SessionQuery
        | PanelField.ProfileFilter
        | PanelField.ChannelFilter
        | PanelField.PathFilter -> true
        | _ -> false

[<RequireQualifiedAccess>]
type PanelOwner =
    | Active
    | Conversation of string

/// Composer state is scoped by conversation and input mode.
[<RequireQualifiedAccess>]
type EditorKey =
    | Message of conversation: string
    | ChannelMessage of channelId: string
    | Shell of conversation: string
    | Panel of conversation: string * field: PanelField

    static member prompt =
        function
        | ActiveSurface.Session key -> EditorKey.Message key
        | ActiveSurface.Channel cid -> EditorKey.ChannelMessage cid

    static member composer conversation shell =
        if shell then
            EditorKey.Shell conversation
        else
            EditorKey.Message conversation

[<RequireQualifiedAccess>]
type ReaderSlot =
    | Recovered of string
    | Part of int
    | Diagnostics
    | Body
    | Summary
    | Help
    | Call

    member this.key =
        match this with
        | ReaderSlot.Recovered id -> "recovered-" + id
        | ReaderSlot.Part index -> "part-" + string<int> index
        | ReaderSlot.Diagnostics -> "diagnostics"
        | ReaderSlot.Body -> "body"
        | ReaderSlot.Summary -> "summary"
        | ReaderSlot.Help -> "help"
        | ReaderSlot.Call -> "call"

[<RequireQualifiedAccess>]
type ReaderKey =
    | Conversation of conversation: string
    | Channel of channelId: string
    | Panel of conversation: string * panel: PanelKind * slot: ReaderSlot option

[<RequireQualifiedAccess>]
type CopyContent =
    | Record of Galatea.Protocol.RecordField
    | ShellOutput

    member this.source =
        match this with
        | CopyContent.Record field -> field
        | CopyContent.ShellOutput -> Galatea.Protocol.RecordField.Text

[<RequireQualifiedAccess>]
type FocusRegion =
    | Omni
    | Composer
    | Conversation
    | Panel
    | Avatar

    member this.key =
        match this with
        | FocusRegion.Omni -> "omni"
        | FocusRegion.Composer -> "composer"
        | FocusRegion.Conversation -> "conversation"
        | FocusRegion.Panel -> "panel"
        | FocusRegion.Avatar -> "avatar"

    static member ofKey =
        function
        | "omni" -> FocusRegion.Omni
        | ""
        | "composer" -> FocusRegion.Composer
        | "conversation" -> FocusRegion.Conversation
        | "panel" -> FocusRegion.Panel
        | "avatar" -> FocusRegion.Avatar
        | _ -> FocusRegion.Composer

[<RequireQualifiedAccess>]
type AvatarControl =
    | Stage

    member this.key =
        match this with
        | AvatarControl.Stage -> "avatar:stage"

[<RequireQualifiedAccess>]
type ComposerControl =
    | Editor
    | Sharing
    | Todo

    /// Control keys are `<region>:<control>`, so the editor key differs from its region key.
    member this.key =
        match this with
        | ComposerControl.Editor -> "composer:editor"
        | ComposerControl.Sharing -> "composer:sharing"
        | ComposerControl.Todo -> "composer:todo"

    static member tryOfKey key =
        [ ComposerControl.Editor; ComposerControl.Sharing; ComposerControl.Todo ]
        |> List.tryFind (fun control -> control.key = key)

[<RequireQualifiedAccess>]
type OmniControl =
    | Editor
    | Card

    member this.key =
        match this with
        | OmniControl.Editor -> "omni:editor"
        | OmniControl.Card -> "omni:card"

[<RequireQualifiedAccess>]
type PanelButton =
    | SaveAsDefault
    | StepChoice of DetailFieldId * direction: int
    | Compact
    | BrowseTools
    | FollowUp
    | VisitAttention
    | ManageChannel
    | Coordinator
    | MuteMember
    | TriggerMember
    | RemoveMember
    | Fork
    | Submit
    | SubmitAnswer of session: string * question: string
    | PathBack
    | PathForward
    | CopyPath
    | CopySessionId
    | CopyModelId
    | CopyAuthCommand
    | Save
    | EditExternal
    | EditExternalField of DetailFieldId
    | ClearBudget
    | SaveMember
    | Cancel
    | Delete
    | ConfirmDelete
    | CancelDelete
    | ClearModel
    | BrowseDetail of DetailFieldId
    | CycleChoice of DetailFieldId
    | MoveHook of direction: int
    | NewProfile
    | StartProfile of chooseDirectory: bool
    | NewChannel of Galatea.Protocol.ChannelKind
    | AddMember
    | MemberSource of ChannelMemberSource
    | OpenChannel
    | StepWaitingMember of session: string * direction: int
    | OpenMemberSession of session: string
    | CancelMemberTurn of session: string
    | RefreshMetadata
    | CloseSession
    | MoreResults
    | LoadArguments
    | LoadDiff
    | CopyArguments
    | CopyOutput
    | CopyMarkdown
    | CopySource
    | InspectCall
    | LoadText
    | DismissNotice
    | Reconnect
    | NextQuestion
    | Rename
    | OpenParent
    | RefreshCapabilities
    | StartEmptyDraftTools
    | KeepWork
    | StopWork
    | PathHome
    | PathHidden
    | PathAllFiles
    | PathSelectFolder
    | PathClear
    | LoadPartText of string * int
    | CopyPartText of string * int
    | RestoreRecovered of string
    | CopyRecovered of string
    | RetryAdmission of string
    | RetryAnswer of string
    | ReconnectAnswer of string

    member this.key =
        match this with
        | PanelButton.SaveAsDefault -> "save-as-default"
        | PanelButton.StepChoice(field, direction) ->
            "detail:choice:" + field.key + (if direction < 0 then ":previous" else ":next")
        | PanelButton.Compact -> "compact"
        | PanelButton.BrowseTools -> "browse-tools"
        | PanelButton.FollowUp -> "follow-up"
        | PanelButton.VisitAttention -> "visit-attention"
        | PanelButton.ManageChannel -> "manage-channel"
        | PanelButton.Coordinator -> "member-coordinator"
        | PanelButton.MuteMember -> "member-mute"
        | PanelButton.TriggerMember -> "member-trigger"
        | PanelButton.RemoveMember -> "member-remove"
        | PanelButton.Fork -> "fork"
        | PanelButton.Submit -> "submit"
        | PanelButton.SubmitAnswer(session, question) -> "submit-answer:" + session + ":" + question
        | PanelButton.PathBack -> "path-back"
        | PanelButton.PathForward -> "path-forward"
        | PanelButton.CopyPath -> "copy-path"
        | PanelButton.CopySessionId -> "copy-session-id"
        | PanelButton.CopyModelId -> "copy-model-id"
        | PanelButton.CopyAuthCommand -> "copy-auth-command"
        | PanelButton.Save -> "detail:save"
        | PanelButton.EditExternal -> "detail:external-editor"
        | PanelButton.EditExternalField field -> "detail:external-editor:" + field.key
        | PanelButton.ClearBudget -> "detail:clear-budget"
        | PanelButton.SaveMember -> "detail:save-member"
        | PanelButton.Cancel -> "detail:cancel"
        | PanelButton.Delete -> "detail:delete"
        | PanelButton.ConfirmDelete -> "detail:confirm-delete"
        | PanelButton.CancelDelete -> "detail:cancel-delete"
        | PanelButton.ClearModel -> "detail:clear"
        | PanelButton.BrowseDetail field -> "detail:browse:" + field.key
        | PanelButton.CycleChoice field -> "detail:choice:" + field.key
        | PanelButton.MoveHook direction -> if direction < 0 then "detail:up" else "detail:down"
        | PanelButton.NewProfile -> "detail:new"
        | PanelButton.StartProfile chooseDirectory ->
            if chooseDirectory then
                "detail:start-directory"
            else
                "detail:start"
        | PanelButton.NewChannel kind -> "detail:new-" + kind.key
        | PanelButton.AddMember -> "detail:add-member"
        | PanelButton.MemberSource source -> "detail:source:" + source.key
        | PanelButton.OpenChannel -> "detail:open-channel"
        | PanelButton.StepWaitingMember(session, direction) ->
            (if direction < 0 then
                 "detail:previous-member:"
             else
                 "detail:next-member:")
            + session
        | PanelButton.OpenMemberSession session -> "detail:open-member-session:" + session
        | PanelButton.CancelMemberTurn session -> "detail:cancel-member-turn:" + session
        | PanelButton.RefreshMetadata -> "refresh-metadata"
        | PanelButton.CloseSession -> "close-session"
        | PanelButton.MoreResults -> "more-results"
        | PanelButton.LoadArguments -> "load-arguments"
        | PanelButton.LoadDiff -> "load-diff"
        | PanelButton.CopyArguments -> "copy-arguments"
        | PanelButton.CopyOutput -> "copy-output"
        | PanelButton.CopyMarkdown -> "copy-markdown"
        | PanelButton.CopySource -> "copy-source"
        | PanelButton.InspectCall -> "inspect-call"
        | PanelButton.LoadText -> "load-text"
        | PanelButton.DismissNotice -> "dismiss-notice"
        | PanelButton.Reconnect -> "reconnect"
        | PanelButton.NextQuestion -> "next-question"
        | PanelButton.Rename -> "rename"
        | PanelButton.OpenParent -> "open-parent"
        | PanelButton.RefreshCapabilities -> "refresh-capabilities"
        | PanelButton.StartEmptyDraftTools -> "start-empty-draft-tools"
        | PanelButton.KeepWork -> "keep-work"
        | PanelButton.StopWork -> "stop-work"
        | PanelButton.PathHome -> "path-home"
        | PanelButton.PathHidden -> "path-hidden"
        | PanelButton.PathAllFiles -> "path-all-files"
        | PanelButton.PathSelectFolder -> "path-select-folder"
        | PanelButton.PathClear -> "path-clear"
        | PanelButton.LoadPartText(id, index) -> "load-part-text:" + id + ":" + string<int> index
        | PanelButton.CopyPartText(id, index) -> "copy-part-text:" + id + ":" + string<int> index
        | PanelButton.RestoreRecovered id -> "restore-recovered:" + id
        | PanelButton.CopyRecovered id -> "copy-recovered:" + id
        | PanelButton.RetryAdmission(id) -> "retry-admission:" + id
        | PanelButton.RetryAnswer(id) -> "retry-answer:" + id
        | PanelButton.ReconnectAnswer(id) -> "reconnect-answer:" + id

[<RequireQualifiedAccess>]
type PanelScroll =
    | Content
    | ToolDetails of string

    member this.key =
        match this with
        | PanelScroll.Content -> "content"
        | PanelScroll.ToolDetails name -> "tool:" + name

[<RequireQualifiedAccess>]
type PanelControlKey =
    | Button of panel: PanelKind * control: PanelButton
    | Entry of panel: PanelKind * field: PanelField
    | List of PanelListKey
    | Display of panel: PanelKind * slot: ReaderSlot option
    | Scroll of panel: PanelKind * slot: PanelScroll

    member this.key =
        match this with
        | PanelControlKey.Button(panel, control) -> panel.key + ":button:" + control.key
        | PanelControlKey.Entry(panel, field) -> panel.key + ":entry:" + field.key
        | PanelControlKey.List listKey -> listKey.terminalKey
        | PanelControlKey.Display(panel, slot) ->
            panel.key
            + (slot |> Option.map (fun s -> ":" + s.key) |> Option.defaultValue "")
            + ":display"
        | PanelControlKey.Scroll(panel, slot) -> panel.key + ":scroll:" + slot.key

    static member list panel slot =
        (PanelControlKey.List { panel = panel; slot = slot }).key

    static member button panel label =
        (PanelControlKey.Button(panel, label)).key

    static member entry panel label =
        (PanelControlKey.Entry(panel, label)).key

    static member display panel slot =
        (PanelControlKey.Display(panel, slot)).key

    static member scroll panel name =
        (PanelControlKey.Scroll(panel, name)).key
