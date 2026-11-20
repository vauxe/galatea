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
        | SettingField.LocalRoot -> "local.root"
        | SettingField.Workdir -> "workdir"
        | SettingField.Tools -> "tools"

    member this.label =
        match this with
        | SettingField.Kind -> "Provider"
        | SettingField.Model -> "Model"
        | SettingField.BaseUrl -> "Base URL"
        | SettingField.KeyEnvironment -> "API key variable"
        | SettingField.AuthFile -> "Auth file"
        | SettingField.ContextWindow -> "Context window"
        | SettingField.MaxTokens -> "Max output tokens"
        | SettingField.ReasoningEffort -> "Reasoning effort"
        | SettingField.LocalRoot -> "Local root"
        | SettingField.Workdir -> "Working directory"
        | SettingField.Tools -> "Allowed tools"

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
    | SettingsFilter
    | ModelFilter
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
        | ReaderSlot.Part index -> "part-" + string<int> index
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
    | Omni
    | Composer
    | Conversation
    | Panel
    | Other of string

    member this.key =
        match this with
        | FocusRegion.Omni -> "omni"
        | FocusRegion.Composer -> "composer"
        | FocusRegion.Conversation -> "conversation"
        | FocusRegion.Panel -> "panel"
        | FocusRegion.Other value -> value

    static member ofKey =
        function
        | "omni" -> FocusRegion.Omni
        | ""
        | "composer" -> FocusRegion.Composer
        | "conversation" -> FocusRegion.Conversation
        | "panel" -> FocusRegion.Panel
        | value -> FocusRegion.Other value

[<RequireQualifiedAccess>]
type AvatarControl =
    | Stage

    member this.key =
        match this with
        | AvatarControl.Stage -> "avatar-stage"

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

[<RequireQualifiedAccess>]
type OmniControl =
    | Editor
    | Preview
    | Card

    member this.key =
        match this with
        | OmniControl.Editor -> "omni:editor"
        | OmniControl.Preview -> "omni.preview"
        | OmniControl.Card -> "omni-palette"

[<RequireQualifiedAccess>]
type PanelControlKey =
    | Button of panel: PanelKind * label: string
    | Entry of panel: PanelKind * label: string
    | List of PanelListKey
    | Display of panel: PanelKind * slot: ReaderSlot option
    | Scroll of panel: PanelKind * name: string

    member this.key =
        match this with
        | PanelControlKey.Button(panel, "") -> panel.key + ":button"
        | PanelControlKey.Button(panel, label) -> panel.key + ":button:" + label
        | PanelControlKey.Entry(panel, "") -> panel.key + ":entry"
        | PanelControlKey.Entry(panel, label) -> panel.key + ":entry:" + label
        | PanelControlKey.List listKey -> listKey.terminalKey
        | PanelControlKey.Display(panel, slot) ->
            panel.key
            + (slot |> Option.map (fun s -> ":" + s.key) |> Option.defaultValue "")
            + ":display"
        | PanelControlKey.Scroll(panel, name) -> panel.key + ":scroll:" + name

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

    static member isBackButton (panel: PanelKind) (key: string) =
        key = PanelControlKey.button panel "Back"

    static member isFilterEntry(key: string) =
        key.EndsWith(":entry:Filter", System.StringComparison.Ordinal)
