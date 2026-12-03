namespace Galatea.Tui

open Galatea.Protocol
open Galatea.Terminal

[<RequireQualifiedAccess>]
type RoomEditorMode =
    | Create
    | Manage of RoomSnapshot

[<RequireQualifiedAccess>]
type RoomEditorSelection =
    | Inline of int
    | Member of string
    | ExistingSessions

type RoomEditorModel =
    { fields: Map<RoomField, TextEditor>
      mode: RoomEditorMode
      selection: RoomEditorSelection option
      drafts: int list
      nextDraft: int
      existing: string list
      members: Map<string, RoomMemberEdit>
      profiles: string list option
      candidatesLoaded: bool
      candidates: SessionListEntry list
      nextSession: string option
      pendingWorkdirDraft: (PanelId * int) option }

    static member Empty mode =
        { fields = Map.empty
          mode = mode
          selection = None
          drafts = []
          nextDraft = 0
          existing = []
          members = Map.empty
          profiles = None
          candidatesLoaded = false
          candidates = []
          nextSession = None
          pendingWorkdirDraft = None }

[<RequireQualifiedAccess>]
type ChannelDetail =
    | Edit of RoomEditorModel
    | Loading of roomId: string
    | ConfirmDelete of roomId: string * title: string

[<RequireQualifiedAccess>]
type ChannelAction =
    | Open of string
    | Manage of string
    | CreateTemplate of RoomTemplate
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
    | ToggleMuted of string


module RoomEditorModel =
    let seed values (model: RoomEditorModel) =
        let fields =
            (model.fields, values)
            ||> List.fold (fun fields (id, text) ->
                let editor =
                    match Map.tryFind id fields with
                    | Some editor -> editor.Replace text
                    | None -> TextEditor text

                Map.add id editor fields)

        { model with fields = fields }

    let supportsWorkdir index (model: RoomEditorModel) =
        List.contains index model.drafts
        && (model.fields.TryFind(RoomField.Member(index, ChannelMemberField.ChatOnly))
            |> Option.forall (fun editor -> editor.Text <> "true"))
