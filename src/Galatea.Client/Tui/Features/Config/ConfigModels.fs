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
    | Theme of ClientTheme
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
        | SettingChoice.Theme value -> value.key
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
    | SessionEffort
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

[<NoComparison>]
type SettingsModel =
    {
        fields: Map<FormField, TextEditor>
        settings: SettingsSnapshot option
        filter: TextEditor
        selected: string option
        pendingPick: (PanelId * FormField) option
    }

    member this.Select value = { this with selected = Some value }

    static member Empty =
        {
            fields = Map.empty
            settings = None
            filter = EmptyEditor.value
            selected = None
            pendingPick = None
        }

[<NoComparison>]
type ConfigDetailModel =
    {
        selected: string option
        detail: SettingsDetail
        settings: SettingsSnapshot option
        fields: Map<FormField, TextEditor>
        pendingPathField: (PanelId * ConfigFieldId) option
    }

    member this.Select value = { this with selected = Some value }

    static member Create(detail, settings) =
        {
            selected = None
            detail = detail
            settings = settings
            fields = Map.empty
            pendingPathField = None
        }

[<NoComparison>]
type ModelPickerModel =
    {
        settings: SettingsSnapshot option
        effort: string option
        customModel: (string option * TextEditor) option
        saveDefault: bool
        selected: string option
        filter: TextEditor
        availableModels: Map<string option, AvailableModelState>
    }

    static member Create settings =
        {
            settings = settings
            effort = None
            customModel = None
            saveDefault = true
            selected = None
            filter = EmptyEditor.value
            availableModels = Map.empty
        }

module internal ModelPickerModel =
    let modelKey provider model =
        defaultArg provider "" + ":model:" + model

    let customKey provider = defaultArg provider "" + ":custom"

    let select value model =
        { model with
            selected = Some value
            customModel =
                model.customModel
                |> Option.filter (fun (provider, _) -> value = customKey provider)
        }

    let highlighted (settings: SettingsSnapshot option) activeProvider activeModel (model: ModelPickerModel) =
        match model.customModel, model.selected with
        | Some(provider, editor), _ -> provider, Some(editor.Text.Trim())
        | None, Some key ->
            match key.Split(':', 3) with
            | [| provider; "model"; slug |] -> (if provider = "" then None else Some provider), Some slug
            | [| provider; "custom" |] ->
                let provider = if provider = "" then None else Some provider
                provider, (if provider = activeProvider then activeModel else None)
            | _ -> None, None
        | None, None when activeModel.IsNone ->
            let first =
                settings
                |> Option.bind _.config.providers
                |> Option.bind (Map.keys >> Seq.tryHead)

            let provider = first |> Option.orElse activeProvider

            let slug =
                provider
                |> Option.bind (fun name ->
                    settings
                    |> Option.bind (fun settings -> settings.provider_models.TryFind name)
                    |> Option.bind List.tryHead)

            provider, slug
        | None, None -> activeProvider, activeModel

    let discoveryProvider settings activeProvider activeModel model =
        highlighted settings activeProvider activeModel model
        |> fst
        |> Option.filter (fun provider ->
            settings
            |> Option.bind (fun (snapshot: SettingsSnapshot) -> snapshot.config.providers)
            |> Option.exists (Map.containsKey provider))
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
                | None when active.IsSome -> active
                | _ -> Some(keys |> List.tryHead |> Option.defaultValue custom)
            | _ -> model.selected

        { model with
            selected = selected
            availableModels = model.availableModels.Add(provider, outcome)
        }

[<NoComparison>]
type ProfilesModel =
    {
        names: string list
        filter: TextEditor
        selected: string option
        pendingPick: (PanelId * string) option
    }

    member this.Select value = { this with selected = Some value }

    static member Create names =
        {
            names = names
            filter = EmptyEditor.value
            selected = None
            pendingPick = None
        }

[<NoComparison>]
type ProfileForm =
    {
        mode: ProfileDetail
        fields: Map<FormField, TextEditor>
        pendingPick: (PanelId * string) option
    }

    static member Create mode =
        {
            mode = mode
            fields = Map.empty
            pendingPick = None
        }

[<NoComparison>]
type ToolsModel =
    {
        filter: TextEditor
        selected: string option
    }

    member this.Select value = { this with selected = Some value }

    static member Empty =
        {
            filter = EmptyEditor.value
            selected = None
        }

[<RequireQualifiedAccess>]
type DetailSaveDestination =
    | Collection of selected: string option
    | ChatGptSignIn of name: string

[<RequireQualifiedAccess>]
type DetailAction =
    | ChatGptSignIn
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
    | ConfirmSessionClose of session: string
    | ConfirmWorktreeApply of session: string
    | ConfirmWorktreeReclaim of session: string
    | AcceptHubConfirmation
    | CancelHubConfirmation

[<RequireQualifiedAccess>]
type SettingsMsg =
    | Step of FormField * int
    | Choose of FormField
    | BrowsePath of FormField
    | OpenDetail of SettingsDetail
    | OpenModelPicker
    | OpenTools
    | OpenSetup

[<RequireQualifiedAccess>]
type BackdropDimMsg = | Save

[<RequireQualifiedAccess>]
type ModelPickerMsg =
    | Edit of ModelPickerAction
    | Setup
    | Advanced
    | Refresh

[<RequireQualifiedAccess>]
type ToolsMsg =
    | Search
    | More of query: string * cursor: string
    | Toggle of string
    | StartEmpty
