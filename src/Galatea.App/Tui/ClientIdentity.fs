namespace Galatea.Tui

/// Closed page identity. Keys are emitted only for terminal controls and display.
[<RequireQualifiedAccess>]
type PanelKind =
    | Settings
    | ModelPicker
    | PathPicker
    | Reference
    | Sessions
    | Search
    | Status
    | Question
    | Tools
    | Call
    | Item
    | Diagnostics
    | Help
    | Notice
    | Rename
    | Close
    | Leave
    | Rewind

    member this.key =
        match this with
        | PanelKind.Settings -> "settings"
        | PanelKind.ModelPicker -> "model-picker"
        | PanelKind.PathPicker -> "path-picker"
        | PanelKind.Reference -> "reference"
        | PanelKind.Sessions -> "sessions"
        | PanelKind.Search -> "search"
        | PanelKind.Status -> "status"
        | PanelKind.Question -> "question"
        | PanelKind.Tools -> "tools"
        | PanelKind.Call -> "call"
        | PanelKind.Item -> "item"
        | PanelKind.Diagnostics -> "diagnostics"
        | PanelKind.Help -> "help"
        | PanelKind.Notice -> "notice"
        | PanelKind.Rename -> "rename"
        | PanelKind.Close -> "close"
        | PanelKind.Leave -> "leave"
        | PanelKind.Rewind -> "rewind"

module internal InspectorDeck =
    let tabs = [| PanelKind.Status, "Status"; PanelKind.Settings, "Config" |]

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
type AvatarSettingField =
    | Model
    | Motion
    | Layout
    | Display

    member this.key =
        match this with
        | AvatarSettingField.Model -> "model"
        | AvatarSettingField.Motion -> "motion"
        | AvatarSettingField.Layout -> "layout"
        | AvatarSettingField.Display -> "display"

    member this.label =
        match this with
        | AvatarSettingField.Model -> "Model"
        | AvatarSettingField.Motion -> "Motion"
        | AvatarSettingField.Layout -> "Layout"
        | AvatarSettingField.Display -> "Display"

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
        | AdmissionState.Unknown -> "unknown"
        | AdmissionState.NotSent -> "not sent"
        | AdmissionState.Refused -> "refused"

[<RequireQualifiedAccess>]
type PanelField =
    | QuestionAnswer of question: string
    | Default of SettingField
    | Session of SettingField
    | Avatar of AvatarSettingField
    | CapabilityQuery
    | CustomModel
    | SessionTitle
    | TokenBudget

    | Query
    | SettingsFilter
    | SessionQuery
    | DirectoryFilter
    | PathFilter

    member this.key =
        match this with
        | PanelField.QuestionAnswer id -> "answer:" + id
        | PanelField.Default field -> "default:" + field.key
        | PanelField.Session field -> "session:" + field.key
        | PanelField.Avatar field -> "avatar:" + field.key
        | PanelField.CapabilityQuery -> "capability-query"
        | PanelField.CustomModel -> "custom-model"
        | PanelField.SessionTitle -> "title"
        | PanelField.TokenBudget -> "budget"
        | PanelField.Query -> "query"
        | PanelField.SettingsFilter -> "settings-filter"
        | PanelField.SessionQuery -> "session-query"
        | PanelField.DirectoryFilter -> "directory-filter"
        | PanelField.PathFilter -> "path-filter"

    member this.isClosedChoice =
        match this with
        | PanelField.Default SettingField.Kind
        | PanelField.Avatar(AvatarSettingField.Layout | AvatarSettingField.Display) -> true
        | _ -> false

    member this.searchLike =
        match this with
        | PanelField.Query
        | PanelField.CapabilityQuery
        | PanelField.SettingsFilter
        | PanelField.SessionQuery
        | PanelField.DirectoryFilter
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
    | Shell of conversation: string
    | Panel of conversation: string * field: PanelField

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
    | MessageMode

    /// Control keys are `<region>:<control>`, so the editor key differs from its region key.
    member this.key =
        match this with
        | ComposerControl.Editor -> "composer:editor"
        | ComposerControl.Sharing -> "composer:sharing"
        | ComposerControl.MessageMode -> "composer:message-mode"

    static member tryOfKey key =
        [ ComposerControl.Editor; ComposerControl.Sharing; ComposerControl.MessageMode ]
        |> List.tryFind (fun control -> control.key = key)

[<RequireQualifiedAccess>]
type OmniControl =
    | Editor
    | Preview
    | Card

    member this.key =
        match this with
        | OmniControl.Editor -> "omni:editor"
        | OmniControl.Preview -> "omni:preview"
        | OmniControl.Card -> "omni:card"

[<RequireQualifiedAccess>]
type PanelButton =
    | Back
    | RefreshMetadata
    | CloseSession
    | MoreResults
    | LoadArguments
    | CopyArguments
    | CopyOutput
    | CopyMarkdown
    | CopySource
    | InspectCall
    | LoadText
    | CopyNotice
    | DismissNotice
    | Reconnect
    | NextQuestion
    | Rename
    | ForkBeforePrompt
    | LoadOlderTurns
    | OpenAttentionReason
    | FollowUpParent
    | MoreSessions
    | NewSession
    | CopyStatus
    | OpenParent
    | MoreCapabilities
    | RefreshCapabilities
    | KeepWork
    | StopWork
    | ToggleChildren
    | ToggleAttention
    | CycleSessionState
    | PathBack
    | PathForward
    | PathParent
    | PathHome
    | PathActivate
    | PathExpand
    | PathHidden
    | PathAllFiles
    | PathSelectFolder
    | PathClear
    | PathAuthored
    | Tab of PanelKind
    | LoadPartText of string * int
    | CopyPartText of string * int
    | RestoreRecovered of string
    | CopyRecovered of string
    | RetryAdmission of string
    | RetryAnswer of string
    | ReconnectAnswer of string

    member this.key =
        match this with
        | PanelButton.Back -> "back"
        | PanelButton.RefreshMetadata -> "refresh-metadata"
        | PanelButton.CloseSession -> "close-session"
        | PanelButton.MoreResults -> "more-results"
        | PanelButton.LoadArguments -> "load-arguments"
        | PanelButton.CopyArguments -> "copy-arguments"
        | PanelButton.CopyOutput -> "copy-output"
        | PanelButton.CopyMarkdown -> "copy-markdown"
        | PanelButton.CopySource -> "copy-source"
        | PanelButton.InspectCall -> "inspect-call"
        | PanelButton.LoadText -> "load-text"
        | PanelButton.CopyNotice -> "copy-notice"
        | PanelButton.DismissNotice -> "dismiss-notice"
        | PanelButton.Reconnect -> "reconnect"
        | PanelButton.NextQuestion -> "next-question"
        | PanelButton.Rename -> "rename"
        | PanelButton.ForkBeforePrompt -> "fork-before-prompt"
        | PanelButton.LoadOlderTurns -> "load-older-turns"
        | PanelButton.OpenAttentionReason -> "open-attention-reason"
        | PanelButton.FollowUpParent -> "follow-up-parent"
        | PanelButton.MoreSessions -> "more-sessions"
        | PanelButton.NewSession -> "new-session"
        | PanelButton.CopyStatus -> "copy-status"
        | PanelButton.OpenParent -> "open-parent"
        | PanelButton.MoreCapabilities -> "more-capabilities"
        | PanelButton.RefreshCapabilities -> "refresh-capabilities"
        | PanelButton.KeepWork -> "keep-work"
        | PanelButton.StopWork -> "stop-work"
        | PanelButton.ToggleChildren -> "toggle-children"
        | PanelButton.ToggleAttention -> "toggle-attention"
        | PanelButton.CycleSessionState -> "cycle-session-state"
        | PanelButton.PathBack -> "path-back"
        | PanelButton.PathForward -> "path-forward"
        | PanelButton.PathParent -> "path-parent"
        | PanelButton.PathHome -> "path-home"
        | PanelButton.PathActivate -> "path-activate"
        | PanelButton.PathExpand -> "path-expand"
        | PanelButton.PathHidden -> "path-hidden"
        | PanelButton.PathAllFiles -> "path-all-files"
        | PanelButton.PathSelectFolder -> "path-select-folder"
        | PanelButton.PathClear -> "path-clear"
        | PanelButton.PathAuthored -> "path-authored"
        | PanelButton.Tab(panel) -> "tab:" + panel.key
        | PanelButton.LoadPartText(id, index) -> "load-part-text:" + id + ":" + string<int> index
        | PanelButton.CopyPartText(id, index) -> "copy-part-text:" + id + ":" + string<int> index
        | PanelButton.RestoreRecovered(id) -> "restore-recovered:" + id
        | PanelButton.CopyRecovered(id) -> "copy-recovered:" + id
        | PanelButton.RetryAdmission(id) -> "retry-admission:" + id
        | PanelButton.RetryAnswer(id) -> "retry-answer:" + id
        | PanelButton.ReconnectAnswer(id) -> "reconnect-answer:" + id

[<RequireQualifiedAccess>]
type PanelScroll =
    | Content
    | SessionDetails

    member this.key =
        match this with
        | PanelScroll.Content -> "content"
        | PanelScroll.SessionDetails -> "session-details"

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
