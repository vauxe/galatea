namespace Galatea.Tui

/// Closed page identity. Keys are emitted only for terminal controls and display.
[<RequireQualifiedAccess>]
type PanelKind =
    | Settings
    | Model
    | Setup
    | Files
    | Changes
    | Reference
    | References
    | Reader
    | ReaderActions
    | Sessions
    | Search
    | Status
    | Question
    | Goal
    | Budget
    | Tools
    | Call
    | Item
    | Diagnostics
    | Help
    | Notice
    | Preferences
    | Rename
    | Close
    | Rewind

    member this.key =
        match this with
        | PanelKind.Settings -> "settings"
        | PanelKind.Model -> "model"
        | PanelKind.Setup -> "setup"
        | PanelKind.Files -> "files"
        | PanelKind.Changes -> "changes"
        | PanelKind.Reference -> "reference"
        | PanelKind.References -> "references"
        | PanelKind.Reader -> "reader"
        | PanelKind.ReaderActions -> "reader-actions"
        | PanelKind.Sessions -> "sessions"
        | PanelKind.Search -> "search"
        | PanelKind.Status -> "status"
        | PanelKind.Question -> "question"
        | PanelKind.Goal -> "goal"
        | PanelKind.Budget -> "budget"
        | PanelKind.Tools -> "tools"
        | PanelKind.Call -> "call"
        | PanelKind.Item -> "item"
        | PanelKind.Diagnostics -> "diagnostics"
        | PanelKind.Help -> "help"
        | PanelKind.Notice -> "notice"
        | PanelKind.Preferences -> "preferences"
        | PanelKind.Rename -> "rename"
        | PanelKind.Close -> "close"
        | PanelKind.Rewind -> "rewind"

[<RequireQualifiedAccess>]
type PanelListSlot =
    | Main
    | Parts
    | Links
    | Files
    | BlockedCalls
    | ModelChoices
    | ReasoningChoices
    | SettingsFields
    | Capabilities
    | Completion

    member this.key =
        match this with
        | PanelListSlot.Main -> ""
        | PanelListSlot.Parts -> "parts"
        | PanelListSlot.Links -> "links"
        | PanelListSlot.Files -> "files"
        | PanelListSlot.BlockedCalls -> "blocked-calls"
        | PanelListSlot.ModelChoices -> "model-choices"
        | PanelListSlot.ReasoningChoices -> "reasoning-choices"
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
type SettingsScope =
    | Session
    | Defaults

[<RequireQualifiedAccess>]
type SettingField =
    | Kind
    | Model
    | BaseUrl
    | KeyEnvironment
    | AuthFile
    | ContextWindow
    | MaxTokens
    | ReasoningEffort
    | LocalEnabled
    | LocalRoot
    | Workdir
    | Tools

    member this.key =
        match this with
        | SettingField.Kind -> "kind"
        | SettingField.Model -> "model"
        | SettingField.BaseUrl -> "base_url"
        | SettingField.KeyEnvironment -> "key_env"
        | SettingField.AuthFile -> "auth_file"
        | SettingField.ContextWindow -> "context_window"
        | SettingField.MaxTokens -> "max_tokens"
        | SettingField.ReasoningEffort -> "reasoning_effort"
        | SettingField.LocalEnabled -> "local.enabled"
        | SettingField.LocalRoot -> "local.root"
        | SettingField.Workdir -> "workdir"
        | SettingField.Tools -> "tools"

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
    | Accepted
    | Refused

    member this.label =
        match this with
        | AdmissionState.Unknown -> "unknown"
        | AdmissionState.NotSent -> "not sent"
        | AdmissionState.Accepted -> "accepted"
        | AdmissionState.Refused -> "refused"

[<RequireQualifiedAccess>]
type PanelField =
    | QuestionAnswer of question: string
    | Default of SettingField
    | Session of SettingField
    | Model
    | ReasoningEffort
    | GoalObjective
    | CapabilityQuery
    | SessionTitle
    | TokenBudget
    | ByteOffset of path: string
    | ReferenceQuery
    | Line

    | Query
    | SessionQuery
    | DirectoryFilter
    | Path

[<RequireQualifiedAccess>]
type PanelOwner =
    | Page of int64
    | Conversation of string

/// Composer state is scoped by conversation and input mode.
[<RequireQualifiedAccess>]
type EditorKey =
    | Message of conversation: string
    | Shell of conversation: string
    | Panel of conversation: string * field: PanelField
    | Page of viewIdentity: int64 * field: PanelField

    static member composer conversation shell =
        if shell then
            EditorKey.Shell conversation
        else
            EditorKey.Message conversation

[<RequireQualifiedAccess>]
type ReaderSlot =
    | Recovered of string
    | Budget
    | Tools
    | Part of int
    | Diagnostics
    | Body
    | Summary
    | Help
    | Reference
    | Source
    | Call
    | Goal

    member this.key =
        match this with
        | ReaderSlot.Recovered id -> "recovered-" + id
        | ReaderSlot.Budget -> "budget"
        | ReaderSlot.Tools -> "tools"
        | ReaderSlot.Part index -> "part-" + string index
        | ReaderSlot.Diagnostics -> "diagnostics"
        | ReaderSlot.Body -> "body"
        | ReaderSlot.Summary -> "summary"
        | ReaderSlot.Help -> "help"
        | ReaderSlot.Reference -> "reference"
        | ReaderSlot.Source -> "source"
        | ReaderSlot.Call -> "call"
        | ReaderSlot.Goal -> "goal"

[<RequireQualifiedAccess>]
type ReaderKey =
    | Conversation of conversation: string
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
    | Settings
    | Composer
    | Conversation
    | Reader
    | Panel
    | Other of string

    member this.key =
        match this with
        | FocusRegion.Settings -> "settings"
        | FocusRegion.Composer -> "composer"
        | FocusRegion.Conversation -> "conversation"
        | FocusRegion.Reader -> "reader"
        | FocusRegion.Panel -> "panel"
        | FocusRegion.Other value -> value

    static member ofKey =
        function
        | "settings" -> FocusRegion.Settings
        | ""
        | "composer" -> FocusRegion.Composer
        | "conversation" -> FocusRegion.Conversation
        | "reader" -> FocusRegion.Reader
        | "panel" -> FocusRegion.Panel
        | value -> FocusRegion.Other value

[<RequireQualifiedAccess>]
type ComposerControl =
    | Editor
    | References
    | Sharing
    | MessageMode

    member this.key =
        match this with
        | ComposerControl.Editor -> "composer"
        | ComposerControl.References -> "composer.references"
        | ComposerControl.Sharing -> "composer.sharing"
        | ComposerControl.MessageMode -> "composer.message-mode"

    static member tryOfKey =
        function
        | "composer" -> Some ComposerControl.Editor
        | "composer.references" -> Some ComposerControl.References
        | "composer.sharing" -> Some ComposerControl.Sharing
        | "composer.message-mode" -> Some ComposerControl.MessageMode
        | _ -> None
