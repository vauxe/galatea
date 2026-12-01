namespace Galatea.Tui

[<RequireQualifiedAccess>]
type PanelKind =
    | QuickSetup
    | Settings
    | SettingsDetail
    | Profiles
    | RoomEditor
    | ProfileDetail
    | ModelPicker
    | ChoicePicker
    | BackdropDim
    | PathPicker
    | Workspace
    | Search
    | Status
    | Context
    | Question
    | Tools
    | Call
    | Item
    | Diagnostics
    | Btw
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
        | PanelKind.RoomEditor -> "room-editor"
        | PanelKind.ProfileDetail -> "profile-detail"
        | PanelKind.ModelPicker -> "model-picker"
        | PanelKind.ChoicePicker -> "choice-picker"
        | PanelKind.BackdropDim -> "backdrop-dim"
        | PanelKind.PathPicker -> "path-picker"
        | PanelKind.Workspace -> "workspace"
        | PanelKind.Search -> "search"
        | PanelKind.Status -> "status"
        | PanelKind.Context -> "context"
        | PanelKind.Question -> "question"
        | PanelKind.Tools -> "tools"
        | PanelKind.Call -> "call"
        | PanelKind.Item -> "item"
        | PanelKind.Diagnostics -> "diagnostics"
        | PanelKind.Btw -> "btw"
        | PanelKind.Notice -> "notice"
        | PanelKind.Rename -> "rename"
        | PanelKind.Close -> "close"
        | PanelKind.Leave -> "leave"
        | PanelKind.Rewind -> "rewind"

type ListSelection =
    { panel: PanelKind
      slot: string }

    member this.terminalKey =
        let prefix = this.panel.key + ":list"
        if this.slot = "" then prefix else prefix + ":" + this.slot

[<RequireQualifiedAccess>]
type ReaderSlot =
    | Recovered of string
    | Part of int
    | Diagnostics
    | Body
    | Summary
    | Call

    member this.key =
        match this with
        | ReaderSlot.Recovered id -> "recovered-" + id
        | ReaderSlot.Part index -> "part-" + string<int> index
        | ReaderSlot.Diagnostics -> "diagnostics"
        | ReaderSlot.Body -> "body"
        | ReaderSlot.Summary -> "summary"
        | ReaderSlot.Call -> "call"

[<RequireQualifiedAccess>]
type ReaderKey =
    | Conversation of conversation: string
    | Channel of channelId: string
    | Panel of scope: PanelId * conversation: string * panel: PanelKind * slot: ReaderSlot option
