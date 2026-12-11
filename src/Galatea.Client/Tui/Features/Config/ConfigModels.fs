namespace Galatea.Tui

open Galatea.Core
open System
open Galatea.App.Common
open Galatea.Protocol
open Galatea.Terminal

module internal SettingFields =
    let providers (config: ConfigDto) = defaultArg config.providers Map.empty

    let configuredProviders (settings: SettingsSnapshot option) =
        settings
        |> Option.map (fun snapshot -> providers snapshot.config)
        |> Option.defaultValue Map.empty

    let providerChoices = configuredProviders >> Map.keys >> Seq.toList

    let providerModels (settings: SettingsSnapshot option) name =
        settings
        |> Option.bind (fun snapshot -> snapshot.provider_models.TryFind name)
        |> Option.defaultValue []

    let modelChoicesFor provider settings =
        match provider with
        | Some name -> providerModels settings name
        | None ->
            settings
            |> Option.map (fun snapshot ->
                snapshot.provider_models
                |> Map.values
                |> Seq.concat
                |> Seq.distinct
                |> Seq.toList)
            |> Option.defaultValue []

[<RequireQualifiedAccess>]
type ModelPickerAction =
    | StepEffort of int
    | EditCustom of provider: string option
    | ApplyProvider of provider: string option * model: string

[<RequireQualifiedAccess>]
type SettingChoice =
    | Effort of string
    | Permission of PermissionMode
    | Escalation of EscalationPolicy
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
        | SettingChoice.Escalation value -> value.key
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
    | Edit of name: string * savedPermissionMode: PermissionMode option * savedEscalation: EscalationPolicy option
    | ConfirmDelete of name: string

[<NoComparison>]
type SettingsModel =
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

[<NoComparison>]
type ConfigDetailModel =
    {
        selected: string option
        detail: SettingsDetail
        baseVersion: string option
        fields: Map<FormField, TextEditor>
    }

    member this.Select value = { this with selected = Some value }

    static member Create(detail, baseVersion) =
        {
            selected = None
            detail = detail
            baseVersion = baseVersion
            fields = Map.empty
        }

[<RequireQualifiedAccess>]
type ModelSelection =
    | Model of provider: string option * slug: string
    | Custom of provider: string option
    | Advanced

[<NoComparison>]
type ModelPickerModel =
    {
        effort: string option
        customModel: (string option * TextEditor) option
        selected: ModelSelection option
        filter: TextEditor
    }

    static member Empty =
        {
            effort = None
            customModel = None
            selected = None
            filter = EmptyEditor.value
        }

module internal ModelPickerModel =
    let select value model =
        { model with
            selected = value
            customModel =
                model.customModel
                |> Option.filter (fun (provider, _) -> value = Some(ModelSelection.Custom provider))
        }

    let highlighted (settings: SettingsSnapshot option) activeProvider activeModel (model: ModelPickerModel) =
        match model.customModel, model.selected with
        | Some(provider, editor), _ -> provider, Some(editor.Text.Trim())
        | None, Some(ModelSelection.Model(provider, slug)) -> provider, Some slug
        | None, Some(ModelSelection.Custom provider) ->
            provider, (if provider = activeProvider then activeModel else None)
        | None, Some ModelSelection.Advanced -> None, None
        | None, None when activeModel.IsNone ->
            let first = settings |> SettingFields.configuredProviders |> Map.keys |> Seq.tryHead

            let provider = first |> Option.orElse activeProvider

            let slug =
                provider |> Option.bind (SettingFields.providerModels settings >> List.tryHead)

            provider, slug
        | None, None -> activeProvider, activeModel

    let discoveryProvider settings activeProvider activeModel model =
        highlighted settings activeProvider activeModel model
        |> fst
        |> Option.filter (SettingFields.configuredProviders settings).ContainsKey
        |> Option.map Some

    let accept provider outcome currentProvider currentModel (model: ModelPickerModel) =
        let selected =
            match provider, outcome with
            | Some _, AvailableModelState.Ready models ->
                let keys =
                    models |> List.map (fun item -> ModelSelection.Model(provider, item.slug))

                let active =
                    if currentProvider = provider then
                        Option.map (fun slug -> ModelSelection.Model(provider, slug)) currentModel
                    else
                        None

                let custom = ModelSelection.Custom provider

                match model.selected with
                | Some key when key = custom || Some key = active || List.contains key keys -> model.selected
                | None when active.IsSome -> active
                | _ -> Some(keys |> List.tryHead |> Option.defaultValue custom)
            | _ -> model.selected

        { model with selected = selected }

[<NoComparison>]
type ProfilesModel =
    {
        names: string list
        filter: TextEditor
        selected: string option
    }

    member this.Select value = { this with selected = Some value }

    static member Create names =
        {
            names = names
            filter = EmptyEditor.value
            selected = None
        }

[<NoComparison>]
type ProfileForm =
    {
        mode: ProfileDetail
        fields: Map<FormField, TextEditor>
    }

    static member Create mode = { mode = mode; fields = Map.empty }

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
    | SetSessionPermission of PermissionMode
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

type ChoiceValue =
    {
        key: string
        label: string
        description: string
    }

[<RequireQualifiedAccess>]
type ChoiceDestination =
    | ThemeShortcut
    | Settings of parent: PanelId * field: FormField

    member this.field =
        match this with
        | ChoiceDestination.ThemeShortcut -> FormField.Theme
        | ChoiceDestination.Settings(_, field) -> field

type ChoicePickerState =
    {
        destination: ChoiceDestination
        title: string
        options: ChoiceValue list
        selected: string option
    }

    member this.colorEffortLevels =
        this.destination.field = FormField.Session SettingField.ReasoningEffort

[<RequireQualifiedAccess>]
type ChoicePickerAction =
    | Select of string
    | Confirm of string
    | Cancel

[<RequireQualifiedAccess>]
type ChoiceOutcome =
    | Confirmed of ChoiceValue
    | Cancelled

module internal ChoicePicker =
    let cycleChoice choices current delta =
        match choices with
        | [] -> None
        | _ ->
            let ring =
                if List.contains current choices then
                    choices
                else
                    current :: choices

            let index = List.findIndex ((=) current) ring
            let length = ring.Length
            Some ring[(index + delta % length + length) % length]

    let init destination title options selected =
        {
            destination = destination
            title = title
            options = options
            selected = selected
        }

    let update action picker =
        let find key =
            picker.options |> List.tryFind (fun value -> value.key = key)

        match action with
        | ChoicePickerAction.Select key when (find key).IsSome -> { picker with selected = Some key }, None
        | ChoicePickerAction.Confirm key -> picker, (find key |> Option.map ChoiceOutcome.Confirmed)
        | ChoicePickerAction.Cancel -> picker, Some ChoiceOutcome.Cancelled
        | _ -> picker, None
