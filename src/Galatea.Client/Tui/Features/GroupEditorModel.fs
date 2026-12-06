namespace Galatea.Tui

open Galatea.Protocol
open Galatea.Terminal

[<RequireQualifiedAccess>]
type GroupEditorMode =
    | Create
    | Manage of GroupSnapshot

[<RequireQualifiedAccess>]
type GroupEditorSelection =
    | Inline of int
    | Member of string
    | ExistingSessions

[<NoComparison>]
type GroupEditorModel =
    {
        fields: Map<GroupField, TextEditor>
        mode: GroupEditorMode
        selection: GroupEditorSelection option
        drafts: int list
        nextDraft: int
        existing: string list
        coordinatorChange: Change<string>
        members: Map<string, GroupMemberEdit>
        presets: string list option
        selectedPreset: GroupPreset option
        confirmPresetDelete: bool
        profiles: string list option
        candidatesLoaded: bool
        candidates: SessionListEntry list
        nextSession: string option
        pendingDirectory: (PanelId * GroupField) option
    }

    static member Empty mode =
        {
            fields = Map.empty
            mode = mode
            selection = None
            drafts = []
            nextDraft = 0
            existing = []
            coordinatorChange = Change.Keep
            members = Map.empty
            presets = None
            selectedPreset = None
            confirmPresetDelete = false
            profiles = None
            candidatesLoaded = false
            candidates = []
            nextSession = None
            pendingDirectory = None
        }

[<RequireQualifiedAccess>]
[<NoComparison>]
type GroupDetail =
    | Edit of GroupEditorModel
    | Loading of groupId: string
    | ConfirmDelete of groupId: string * title: string

[<RequireQualifiedAccess>]
type GroupAction =
    | Open of string
    | Manage of string
    | CreateGroup
    | ListPresets
    | GetPreset of string
    | SavePreset
    | DeletePreset
    | ChooseTargetDirectory
    | UsePreset
    | Add
    | SelectInline of int
    | ChooseDirectory of int
    | LoadProfiles of int
    | PrefillProfile of int * string
    | RemoveDraftMember of int
    | PickExisting of string option
    | ToggleExisting of string
    | SelectMember of string
    | Save
    | ConfirmDelete
    | RemoveMember of string
    | ToggleCoordinator of string
    | ToggleMuted of string


module GroupEditorModel =
    let seed values (model: GroupEditorModel) =
        let fields =
            (model.fields, values)
            ||> List.fold (fun fields (id, text) ->
                let editor =
                    match Map.tryFind id fields with
                    | Some editor -> editor.Replace text
                    | None -> TextEditor text

                Map.add id editor fields)

        { model with fields = fields }

    let supportsWorkdir index (model: GroupEditorModel) =
        List.contains index model.drafts
        && (model.fields.TryFind(GroupField.Member(index, GroupMemberField.Workspace))
            |> Option.forall (fun editor -> editor.Text <> "none"))
