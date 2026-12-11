namespace Galatea.Tui

open Galatea.Protocol
open Galatea.Terminal

[<RequireQualifiedAccess>]
type GroupHeaderField =
    | Title
    | Archived
    | PresetName
    | TargetDirectory


[<RequireQualifiedAccess>]
type GroupMemberField =
    | Handle
    | Workdir
    | Profile
    | Provider
    | Model
    | Effort
    | RolePrompt
    | Workspace
    | Coordinator


[<RequireQualifiedAccess>]
type GroupField =
    | Group of GroupHeaderField
    | Member of draft: int * GroupMemberField

    member this.key =
        match this with
        | GroupField.Group GroupHeaderField.PresetName -> "group:preset"
        | GroupField.Group GroupHeaderField.TargetDirectory -> "group:target"
        | GroupField.Group GroupHeaderField.Title -> "group:title"
        | GroupField.Group GroupHeaderField.Archived -> "group:archived"
        | GroupField.Member(index, field) ->
            let name =
                match field with
                | GroupMemberField.Handle -> "handle"
                | GroupMemberField.Workdir -> "workdir"
                | GroupMemberField.Profile -> "profile"
                | GroupMemberField.Provider -> "provider"
                | GroupMemberField.Model -> "model"
                | GroupMemberField.Effort -> "effort"
                | GroupMemberField.RolePrompt -> "role-prompt"
                | GroupMemberField.Workspace -> "workspace"
                | GroupMemberField.Coordinator -> "coordinator"

            "group-member:" + string<int> index + ":" + name

type GroupCreation =
    {
        presets: string list option
        selectedPreset: GroupPreset option
        confirmPresetDelete: bool
    }

    static member Empty =
        {
            presets = None
            selectedPreset = None
            confirmPresetDelete = false
        }

type GroupManagement =
    {
        snapshot: GroupSnapshot
        coordinatorChange: Change<string>
        memberEdits: Map<string, GroupMemberEdit>
    }

    static member Create snapshot =
        {
            snapshot = snapshot
            coordinatorChange = Change.Keep
            memberEdits = Map.empty
        }

[<RequireQualifiedAccess>]
type GroupEditorMode =
    | Create of GroupCreation
    | Manage of GroupManagement

[<RequireQualifiedAccess>]
type GroupCandidates =
    | Unloaded
    | Loaded of entries: SessionListEntry list * next: string option

    member this.Entries =
        match this with
        | GroupCandidates.Unloaded -> []
        | GroupCandidates.Loaded(entries, _) -> entries

    member this.Next =
        match this with
        | GroupCandidates.Unloaded -> None
        | GroupCandidates.Loaded(_, next) -> next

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
        profiles: string list option
        candidates: GroupCandidates
    }

    static member Empty mode =
        {
            fields = Map.empty
            mode = mode
            selection = None
            drafts = []
            nextDraft = 0
            existing = []
            profiles = None
            candidates = GroupCandidates.Unloaded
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

    let workspace =
        function
        | "none" -> GroupWorkspace.None
        | "dir_ro" -> GroupWorkspace.DirRo
        | "worktree" -> GroupWorkspace.Worktree
        | _ -> GroupWorkspace.DirRw

    let supportsWorkdir index (model: GroupEditorModel) =
        List.contains index model.drafts
        && (model.fields.TryFind(GroupField.Member(index, GroupMemberField.Workspace))
            |> Option.forall (fun editor -> workspace editor.Text <> GroupWorkspace.None))
