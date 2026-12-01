namespace Galatea.Tui

open System
open Galatea.App.Common
open Galatea.Protocol
open Galatea.Terminal

[<RequireQualifiedAccess>]
type ModelPickerAction =
    | ToggleDefault
    | StepEffort of int
    | EditCustom of provider: string option
    | ApplyProvider of provider: string option * model: string

[<RequireQualifiedAccess>]
type SettingChoice =
    | Effort of string
    | Permission of SessionPermissionMode
    | RawPrompt of bool option
    | Notifications of NotificationMode
    | AvatarDisplay of Galatea.Avatar.AvatarDisplay
    | Color of Galatea.Avatar.StageColor
    | CompanionMode of Galatea.Avatar.CompanionMode
    | CompanionDisplay of Galatea.Avatar.CellDisplay
    | CompanionEmotes of bool
    | AllowUnsandboxed of bool

    member this.key =
        match this with
        | SettingChoice.Effort value -> value
        | SettingChoice.Permission value -> value.key
        | SettingChoice.RawPrompt None -> "profile"
        | SettingChoice.RawPrompt(Some value)
        | SettingChoice.CompanionEmotes value
        | SettingChoice.AllowUnsandboxed value -> if value then "on" else "off"
        | SettingChoice.Notifications value -> value.key
        | SettingChoice.AvatarDisplay value -> Galatea.Avatar.AvatarOptions.displayKey value
        | SettingChoice.Color value -> value.Key
        | SettingChoice.CompanionMode value ->
            match value with
            | Galatea.Avatar.CompanionMode.Auto -> "auto"
            | Galatea.Avatar.CompanionMode.Character id -> "character:" + id
            | Galatea.Avatar.CompanionMode.Off -> "off"
        | SettingChoice.CompanionDisplay value -> value.Key

[<RequireQualifiedAccess>]
type SettingsDetail =
    | Collection of SettingsCollection
    | Provider of original: string option
    | AddProvider of ProviderPreset
    | Mount of index: int option
    | Hook of group: HookGroup * index: int option
    | Model of classifier: bool
    | TokenBudget
    | Rules
    | Shell
    | SessionProfile of names: string list
    | Instructions

[<RequireQualifiedAccess>]
type ProfileDetail =
    | New
    | Loading of name: string
    | Edit of name: string * savedPermissionMode: SessionPermissionMode option
    | ConfirmDelete of name: string

type SettingsModel =
    { fields: Map<FormField, TextEditor>
      settings: SettingsSnapshot option
      filter: TextEditor
      selected: string option
      pendingPick: (PanelId * FormField) option }

    static member Empty =
        { fields = Map.empty
          settings = None
          filter = EmptyEditor.value
          selected = None
          pendingPick = None }

type ConfigDetailModel =
    { detail: SettingsDetail
      settings: SettingsSnapshot option
      fields: Map<FormField, TextEditor>
      pendingPathField: (PanelId * ConfigFieldId) option }

    static member Create(detail, settings) =
        { detail = detail
          settings = settings
          fields = Map.empty
          pendingPathField = None }

type QuickSetupModel =
    { settings: SettingsSnapshot option
      preset: ProviderPreset
      fields: Map<FormField, TextEditor>
      availableModels: (string option * AvailableModelState) option }

    static member Create(settings, preset) =
        { settings = settings
          preset = preset
          fields = Map.empty
          availableModels = None }

module internal QuickSetupModel =
    let discoveryProvider (model: QuickSetupModel) =
        let auth =
            model.fields.TryFind(FormField.Default SettingField.AuthFile)
            |> Option.map _.Text
            |> Option.defaultValue ""

        if
            model.preset.kind = ProviderKind.ChatGpt
            && String.IsNullOrWhiteSpace auth
            && (model.settings |> Option.bind _.default_chatgpt |> Option.exists _.can_query)
        then
            Some None
        else
            None

type ModelPickerModel =
    { settings: SettingsSnapshot option
      effort: string option
      customModel: (string option * TextEditor) option
      saveDefault: bool
      selected: string option
      availableModels: (string option * AvailableModelState) option }

    static member Create settings =
        { settings = settings
          effort = None
          customModel = None
          saveDefault = true
          selected = None
          availableModels = None }

module internal ModelPickerModel =
    let listKey =
        { panel = PanelKind.ModelPicker
          slot = "" }

    let modelKey provider model =
        defaultArg provider "" + ":model:" + model

    let customKey provider = defaultArg provider "" + ":custom"

    let discoveryProvider (settings: SettingsSnapshot option) (model: ModelPickerModel) =
        model.selected
        |> Option.bind (fun key ->
            let separator = key.IndexOf ':'

            if separator > 0 then
                Some(key.Substring(0, separator))
            else
                None)
        |> Option.filter (fun provider ->
            settings
            |> Option.bind _.config.providers
            |> Option.bind (Map.tryFind provider)
            |> Option.exists (fun dto -> dto.kind = ProviderKind.ChatGpt.key))
        |> Option.map Some

    let accept provider outcome currentProvider currentModel (model: ModelPickerModel) =
        let selected =
            match provider, outcome with
            | Some _, AvailableModelState.Ready models ->
                let keys = models |> List.map (fun item -> modelKey provider item.slug)

                let active =
                    if currentProvider = provider then
                        Option.map (modelKey provider) currentModel
                    else
                        None

                let custom = customKey provider

                match model.selected with
                | Some key when key = custom || Some key = active || List.contains key keys -> model.selected
                | _ -> Some(keys |> List.tryHead |> Option.defaultValue custom)
            | _ -> model.selected

        { model with
            selected = selected
            availableModels = Some(provider, outcome) }

type ProfilesModel =
    { names: string list
      filter: TextEditor
      selected: string option
      pendingPick: (PanelId * string) option }

    static member Create names =
        { names = names
          filter = EmptyEditor.value
          selected = None
          pendingPick = None }

type ProfileForm =
    { mode: ProfileDetail
      fields: Map<FormField, TextEditor>
      pendingPick: (PanelId * string) option }

    static member Create mode =
        { mode = mode
          fields = Map.empty
          pendingPick = None }

type ToolsModel =
    { filter: TextEditor
      selected: string option }

    static member Empty =
        { filter = EmptyEditor.value
          selected = None }

[<RequireQualifiedAccess>]
type DetailAction =
    | Open of SettingsDetail
    | Save
    | ClearModel
    | RemoveProvider of string
    | RemoveMount of int
    | RemoveHook of HookGroup * int
    | MoveHook of HookGroup * int * int
    | SetSessionProfile of string option
    | SetSessionPermission of SessionPermissionMode
    | ToggleRawPrompt
    | NewProfile
    | OpenProfile of string
    | ConfirmProfileDelete
    | ConfirmProfileDeleteNamed of name: string
    | DeleteProfile
    | StartProfileNamed of name: string * chooseDirectory: bool
    | StartProfile of browse: bool
    | ConfirmSessionDelete of string
    | DeleteSession
    | CancelSessionDelete

[<RequireQualifiedAccess>]
type SettingsMsg =
    | Step of FormField * int
    | Choose of FormField
    | BrowsePath of FormField
    | OpenDetail of SettingsDetail
    | OpenModelPicker
    | OpenTools
    | OpenQuickSetup

[<RequireQualifiedAccess>]
type BackdropDimMsg = | Save

[<RequireQualifiedAccess>]
type QuickSetupMsg =
    | StepPreset of int
    | Save
    | SelectModel of string
    | Refresh

[<RequireQualifiedAccess>]
type ModelPickerMsg =
    | Edit of ModelPickerAction
    | QuickSetup
    | Advanced
    | Refresh

[<RequireQualifiedAccess>]
type ToolsMsg =
    | Search
    | More of query: string * cursor: string
    | Toggle of string
    | StartEmpty
