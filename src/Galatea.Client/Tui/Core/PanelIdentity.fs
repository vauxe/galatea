namespace Galatea.Tui

[<RequireQualifiedAccess>]
type PanelKind =
    | Setup
    | Settings
    | SettingsDetail
    | Profiles
    | GroupEditor
    | ProfileDetail
    | ModelPicker
    | ChoicePicker
    | BackdropDim
    | PathPicker
    | Hub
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
        | PanelKind.Setup -> "setup"
        | PanelKind.Settings -> "settings"
        | PanelKind.SettingsDetail -> "settings-detail"
        | PanelKind.Profiles -> "profiles"
        | PanelKind.GroupEditor -> "group-editor"
        | PanelKind.ProfileDetail -> "profile-detail"
        | PanelKind.ModelPicker -> "model-picker"
        | PanelKind.ChoicePicker -> "choice-picker"
        | PanelKind.BackdropDim -> "backdrop-dim"
        | PanelKind.PathPicker -> "path-picker"
        | PanelKind.Hub -> "hub"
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

[<RequireQualifiedAccess>]
type PanelList =
    | SettingsFields
    | Capabilities
    | Profiles
    | ConfigCollection
    | Models
    | Paths
    | Choices
    | Hub
    | QuestionOptions
    | GroupQuestionOptions of session: string * question: string

    member this.terminalKey =
        match this with
        | PanelList.SettingsFields -> PanelKind.Settings.key + ":list:settings-fields"
        | PanelList.Capabilities -> PanelKind.Tools.key + ":list:capabilities"
        | PanelList.Profiles -> PanelKind.Profiles.key + ":list"
        | PanelList.ConfigCollection -> PanelKind.SettingsDetail.key + ":list"
        | PanelList.Models -> PanelKind.ModelPicker.key + ":list"
        | PanelList.Paths -> PanelKind.PathPicker.key + ":list"
        | PanelList.Choices -> PanelKind.ChoicePicker.key + ":list"
        | PanelList.Hub -> PanelKind.Hub.key + ":list"
        | PanelList.QuestionOptions -> PanelKind.Question.key + ":list"
        | PanelList.GroupQuestionOptions(session, question) ->
            PanelKind.Question.key + ":list:answer:" + session + ":" + question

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
    | Group of groupId: string
    | Panel of scope: PanelId * conversation: string * panel: PanelKind * slot: ReaderSlot option
