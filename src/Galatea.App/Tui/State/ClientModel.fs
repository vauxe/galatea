namespace Galatea.Tui

open Galatea.App.Common
open System
open System.Collections.Immutable
open System.IO
open System.Text
open Galatea.Avatar
open Galatea.Protocol
open Galatea.Terminal

module SessionDisplay =
    let private meaningful (value: string) =
        if String.IsNullOrWhiteSpace value then
            None
        else
            value.Split([| ' '; '\t'; '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)
            |> String.concat " "
            |> Some

    let name title preview =
        title
        |> Option.bind meaningful
        |> Option.orElseWith (fun () -> meaningful preview)
        |> Option.defaultValue "New session"

    let snapshot (session: SessionSnapshot) = name session.title session.preview

    let listed (session: SessionListEntry) = snapshot session.snapshot

/// A conversation page as the client displays it: items derived from the page's messages and tasks.
type HistoryPage =
    { snapshot: int64 option
      entries: ClientItem list
      cursor: string option }

[<RequireQualifiedAccess>]
type BindingChoice =
    | Inherited of string option
    | Explicit of string

    member this.value =
        match this with
        | BindingChoice.Inherited value -> value
        | BindingChoice.Explicit value -> Some value

    member this.explicitValue =
        match this with
        | BindingChoice.Inherited _ -> None
        | BindingChoice.Explicit value -> Some value

    member this.withDefault value =
        match this with
        | BindingChoice.Inherited _ -> BindingChoice.Inherited value
        | BindingChoice.Explicit _ -> this

    member this.choose value =
        value |> Option.map BindingChoice.Explicit |> Option.defaultValue this

/// Storage identity and optional display entry are separate coordinates.
type HistoryTarget =
    { record: RecordId
      entry: string option }

    static member recordOnly record = { record = record; entry = None }
    static member displayed record entry = { record = record; entry = Some entry }

[<RequireQualifiedAccess>]
type SessionDeletion =
    | Confirm of session: string * force: bool
    | ForceSubtree of session: string

[<RequireQualifiedAccess>]
type RoomTemplate =
    | Roleplay
    | Roundtable
    | Blank

[<RequireQualifiedAccess>]
type WorkspaceRowId =
    | Room of string
    | Session of string
    | NewRoom of RoomTemplate
    | MoreSessions of string

[<RequireQualifiedAccess>]
type WorkspaceStart =
    | Relevant
    | Rooms
    | Sessions

type SessionBrowserState =
    { page: (string * SessionPage) option
      expandedSessions: Set<string>
      focusedRow: WorkspaceRowId option
      workspaceStart: WorkspaceStart
      attentionOnly: bool
      deletion: SessionDeletion option }

    static member Empty =
        { page = None
          expandedSessions = Set.empty
          focusedRow = None
          workspaceStart = WorkspaceStart.Relevant
          attentionOnly = false
          deletion = None }

type ReferenceSearch =
    { id: string
      query: string
      paths: string list option }

type ItemInspectionState =
    { itemId: string
      text: string
      fromSelection: bool
      codeBlock: string option
      selectedPartIndex: int option }

module ItemInspectionState =
    let empty =
        { itemId = ""
          text = ""
          fromSelection = false
          codeBlock = None
          selectedPartIndex = None }

[<RequireQualifiedAccess>]
type ExternalEditTarget =
    | Composer of EditorKey
    | Panel of scope: PanelId * field: PanelField

[<RequireQualifiedAccess>]
type ModelPickerAction =
    | ToggleDefault
    | StepEffort of int
    | EditCustom of provider: string option
    | ApplyProvider of provider: string option * model: string

[<RequireQualifiedAccess>]
type ChoiceValue =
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
        | ChoiceValue.Effort value -> value
        | ChoiceValue.Permission value -> value.key
        | ChoiceValue.RawPrompt None -> "profile"
        | ChoiceValue.RawPrompt(Some value)
        | ChoiceValue.CompanionEmotes value
        | ChoiceValue.AllowUnsandboxed value -> if value then "on" else "off"
        | ChoiceValue.Notifications value -> value.key
        | ChoiceValue.AvatarDisplay value -> Galatea.Avatar.AvatarOptions.displayKey value
        | ChoiceValue.Color value -> value.Key
        | ChoiceValue.CompanionMode value ->
            match value with
            | Galatea.Avatar.CompanionMode.Auto -> "auto"
            | Galatea.Avatar.CompanionMode.Character id -> "character:" + id
            | Galatea.Avatar.CompanionMode.Off -> "off"
        | ChoiceValue.CompanionDisplay value -> value.Key

type ChoicePickerState =
    { field: PanelField
      saveDefault: bool option }

[<RequireQualifiedAccess>]
type ChoicePickerAction =
    | ToggleDefault
    | Confirm of ChoiceValue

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
type ProfileDetail =
    | New
    | Loading of name: string
    | Edit of name: string * savedPermissionMode: SessionPermissionMode option
    | ConfirmDelete of name: string

type ChannelReturn =
    { channelId: string
      bookmark: TranscriptBookmark }

type ChannelStream =
    { handle: string
      text: ClientText
      utf8Bytes: int64 }

type ChannelView =
    { snapshot: RoomSnapshot
      messages: Map<int64, RoomMessage>
      streams: Map<string, ChannelStream>
      syncedThrough: int64
      historyRequest: string option }

[<RequireQualifiedAccess>]
type RoomEditorMode =
    | Create
    | Manage of RoomSnapshot

[<RequireQualifiedAccess>]
type RoomEditorSelection =
    | Inline of int
    | Member of string
    | ExistingSessions

type RoomEditor =
    { mode: RoomEditorMode
      selection: RoomEditorSelection option
      drafts: int list
      nextDraft: int
      existing: string list
      members: Map<string, RoomMemberEdit>
      profiles: string list option
      candidates: SessionListEntry list
      nextSession: string option }

    static member Empty mode =
        { mode = mode
          selection = None
          drafts = []
          nextDraft = 0
          existing = []
          members = Map.empty
          profiles = None
          candidates = []
          nextSession = None }

[<RequireQualifiedAccess>]
type ChannelDetail =
    | Edit of RoomEditor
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

[<RequireQualifiedAccess>]
type PanelState =
    | QuickSetup of SettingsSnapshot option * preset: ProviderPreset
    | Settings of SettingsSnapshot option
    | ModelPicker of
        settings: SettingsSnapshot option *
        effort: string option *
        customProvider: string option *
        saveDefault: bool
    | ChoicePicker of ChoicePickerState
    | BackdropDim
    | SettingsDetail of SettingsDetail * SettingsSnapshot option
    | Profiles of string list
    | ChannelDetail of ChannelDetail
    | ProfileDetail of ProfileDetail
    | PathPicker of PathPickerState
    | Reference of ReferenceSearch option
    | Search of HistoryPage option
    | Rewind of TranscriptScrollState option
    | Question of QuestionSnapshot option
    | Workspace of SessionBrowserState
    | Status
    | Context of ContextBreakdownSnapshot option
    | Tools
    | Call of string
    | Item of ItemInspectionState
    | Diagnostics of ItemInspectionState
    | Btw of question: string * answer: string option
    | Help
    | Notice
    | Rename
    | Close
    | Leave

    member this.kind =
        match this with
        | PanelState.QuickSetup _ -> PanelKind.QuickSetup
        | PanelState.Settings _ -> PanelKind.Settings
        | PanelState.SettingsDetail _ -> PanelKind.SettingsDetail
        | PanelState.Profiles _ -> PanelKind.Profiles
        | PanelState.ChannelDetail _ -> PanelKind.RoomEditor
        | PanelState.ProfileDetail _ -> PanelKind.ProfileDetail
        | PanelState.ModelPicker _ -> PanelKind.ModelPicker
        | PanelState.ChoicePicker _ -> PanelKind.ChoicePicker
        | PanelState.BackdropDim -> PanelKind.BackdropDim
        | PanelState.PathPicker _ -> PanelKind.PathPicker
        | PanelState.Reference _ -> PanelKind.Reference
        | PanelState.Search _ -> PanelKind.Search
        | PanelState.Rewind _ -> PanelKind.Rewind
        | PanelState.Question _ -> PanelKind.Question
        | PanelState.Workspace _ -> PanelKind.Workspace
        | PanelState.Status -> PanelKind.Status
        | PanelState.Context _ -> PanelKind.Context
        | PanelState.Tools -> PanelKind.Tools
        | PanelState.Call _ -> PanelKind.Call
        | PanelState.Item _ -> PanelKind.Item
        | PanelState.Diagnostics _ -> PanelKind.Diagnostics
        | PanelState.Btw _ -> PanelKind.Btw
        | PanelState.Help -> PanelKind.Help
        | PanelState.Notice -> PanelKind.Notice
        | PanelState.Rename -> PanelKind.Rename
        | PanelState.Close -> PanelKind.Close
        | PanelState.Leave -> PanelKind.Leave

module PanelState =
    let tryCreate =
        function
        | PanelKind.QuickSetup -> Some(PanelState.QuickSetup(None, Galatea.App.Common.ProviderPresets.anthropic))
        | PanelKind.Settings -> Some(PanelState.Settings None)
        | PanelKind.Profiles -> Some(PanelState.Profiles [])
        | PanelKind.Btw
        | PanelKind.RoomEditor
        | PanelKind.SettingsDetail
        | PanelKind.ChoicePicker
        | PanelKind.BackdropDim
        | PanelKind.ProfileDetail
        | PanelKind.PathPicker -> None
        | PanelKind.ModelPicker -> Some(PanelState.ModelPicker(None, None, None, true))
        | PanelKind.Reference -> Some(PanelState.Reference None)
        | PanelKind.Search -> Some(PanelState.Search None)
        | PanelKind.Rewind -> Some(PanelState.Rewind None)
        | PanelKind.Question -> Some(PanelState.Question None)
        | PanelKind.Workspace -> Some(PanelState.Workspace SessionBrowserState.Empty)
        | PanelKind.Status -> Some(PanelState.Status)
        | PanelKind.Context -> Some(PanelState.Context None)
        | PanelKind.Tools -> Some(PanelState.Tools)
        | PanelKind.Call -> Some(PanelState.Call "")
        | PanelKind.Item -> Some(PanelState.Item ItemInspectionState.empty)
        | PanelKind.Diagnostics -> Some(PanelState.Diagnostics ItemInspectionState.empty)
        | PanelKind.Help -> Some(PanelState.Help)
        | PanelKind.Notice -> Some(PanelState.Notice)
        | PanelKind.Rename -> Some(PanelState.Rename)
        | PanelKind.Close -> Some(PanelState.Close)
        | PanelKind.Leave -> Some(PanelState.Leave)

[<RequireQualifiedAccess>]
type AvailableModelState =
    | Loading of requestId: string
    | Ready of AvailableModel list
    | Failed of string

/// Navigation metadata is shared; each panel variant owns its accepted data.
type ClientPanel =
    { scope: PanelId
      listSelections: Map<PanelListKey, string>
      view: UiViewState
      editors: Map<PanelField, TextEditor>
      owner: string
      state: PanelState
      request: string option
      availableModels: (string option * AvailableModelState) option
      notice: string option }

    member this.name = this.state.kind
    member this.listViewKey(slot: PanelListSlot) = PanelControlKey.list this.name slot

    member this.inspection =
        match this.state with
        | PanelState.Item value
        | PanelState.Diagnostics value -> value
        | _ -> ItemInspectionState.empty

    member this.referenceSearch =
        match this.state with
        | PanelState.Reference search -> search
        | _ -> None

    member this.settings =
        match this.state with
        | PanelState.QuickSetup(settings, _)
        | PanelState.Settings settings
        | PanelState.ModelPicker(settings, _, _, _)
        | PanelState.SettingsDetail(_, settings) -> settings
        | _ -> None

    member this.settingField =
        match this.state with
        | PanelState.ModelPicker _ when this.editors.ContainsKey PanelField.CustomModel -> Some PanelField.CustomModel
        | _ -> None

    member this.sessions =
        match this.state with
        | PanelState.Workspace browser -> Some browser
        | _ -> None

    member this.sessionPage = this.sessions |> Option.bind _.page |> Option.map snd

    member this.sessionRows =
        this.sessionPage
        |> Option.map (fun page ->
            page.entries
            |> List.map (fun entry -> entry.snapshot.session, entry)
            |> Map.ofList)
        |> Option.defaultValue Map.empty

module ClientPanel =
    let create scope owner state =
        { scope = scope
          listSelections = Map.empty
          view = UiViewState.Empty
          editors = Map.empty
          owner = owner
          state = state
          request = None
          availableModels = None
          notice = None }

    let updateSessions update panel =
        match panel.state with
        | PanelState.Workspace browser ->
            { panel with
                state = PanelState.Workspace(update browser) }
        | _ -> panel

    let acceptSettings settings panel =
        match panel.state with
        | PanelState.QuickSetup(_, dialect) ->
            { panel with
                state = PanelState.QuickSetup(Some settings, dialect) }
        | PanelState.Settings _ ->
            { panel with
                state = PanelState.Settings(Some settings) }
        | PanelState.ModelPicker(_, effort, customProvider, saveDefault) ->
            { panel with
                state = PanelState.ModelPicker(Some settings, effort, customProvider, saveDefault) }
        | PanelState.SettingsDetail(SettingsDetail.Collection _ as detail, _) ->
            { panel with
                state = PanelState.SettingsDetail(detail, Some settings) }
        | _ -> panel

    let clearSettingEdit panel =
        match panel.state with
        | PanelState.ModelPicker _ ->
            { panel with
                editors = panel.editors.Remove PanelField.CustomModel }
        | _ -> panel

    let acceptHistory page panel =
        match panel.state with
        | PanelState.Search _ ->
            { panel with
                state = PanelState.Search(Some page) }
        | _ -> panel

    let acceptSessions (query: SessionsQuery) (page: SessionPage) =
        updateSessions (fun browser ->
            let previous =
                if query.cursor.IsSome then
                    browser.page |> Option.map (snd >> _.entries) |> Option.defaultValue []
                else
                    []

            let entries =
                previous @ page.entries
                |> List.rev
                |> List.distinctBy _.snapshot.session
                |> List.rev

            let focusedRow, expanded =
                match browser.focusedRow, query.cursor with
                | Some(WorkspaceRowId.MoreSessions selected), Some cursor when selected = cursor ->
                    let existing = previous |> List.map _.snapshot.session |> Set.ofList

                    let firstNew =
                        page.entries
                        |> List.tryFind (fun entry -> not (existing.Contains entry.snapshot.session))

                    match firstNew with
                    | Some entry ->
                        let parents =
                            entries
                            |> List.map (fun row -> row.snapshot.session, row.snapshot.parent)
                            |> Map.ofList

                        let rec ancestors id seen =
                            match parents.TryFind id |> Option.flatten with
                            | Some parent when parents.ContainsKey parent && not (Set.contains parent seen) ->
                                ancestors parent (Set.add parent seen)
                            | _ -> seen

                        let id = entry.snapshot.session

                        Some(WorkspaceRowId.Session id), Set.union browser.expandedSessions (ancestors id Set.empty)
                    | None -> page.cursor |> Option.map WorkspaceRowId.MoreSessions, browser.expandedSessions
                | _ -> browser.focusedRow, browser.expandedSessions

            { browser with
                focusedRow = focusedRow
                expandedSessions = expanded
                page = Some(defaultArg query.query "", { page with entries = entries }) })

[<RequireQualifiedAccess>]
type PanelAction =
    | SetField of PanelField * TextEditor
    | SetFieldText of PanelField * string
    | SetPart of int option
    | ClearSelectedField
    | SelectList of PanelListKey * string
    | SetWorkspaceRow of WorkspaceRowId option
    | ToggleExpandedSession of string


module internal PanelInteraction =
    let update action (panel: ClientPanel) =
        match action with
        | PanelAction.SelectList(key, value) when key.panel = panel.name ->
            { panel with
                listSelections = panel.listSelections.Add(key, value) }
        | PanelAction.SetPart index ->
            match panel.state with
            | PanelState.Item inspection ->
                { panel with
                    state =
                        PanelState.Item
                            { inspection with
                                selectedPartIndex = index } }
            | PanelState.Diagnostics inspection ->
                { panel with
                    state =
                        PanelState.Diagnostics
                            { inspection with
                                selectedPartIndex = index } }
            | _ -> panel
        | PanelAction.SetWorkspaceRow(Some row) ->
            panel
            |> ClientPanel.updateSessions (fun browser -> { browser with focusedRow = Some row })
        | PanelAction.ToggleExpandedSession id ->
            panel
            |> ClientPanel.updateSessions (fun browser ->
                let expanded = browser.expandedSessions

                { browser with
                    expandedSessions =
                        if expanded.Contains id then
                            expanded.Remove id
                        else
                            expanded.Add id })
        | _ -> panel

/// A projection of the pending protocol request, not separately stored state.
type RecordRead =
    { source: RetainedEntry
      field: RecordField
      offset: int64 }

type PendingCopy =
    { target: string
      source: RetainedEntry
      field: CopyContent }

[<RequireQualifiedAccess>]
type MessageOrigin =
    | Composer
    | Shell of displayId: string

    member this.shellDisplayId =
        match this with
        | MessageOrigin.Shell id -> Some id
        | MessageOrigin.Composer -> None

type QueuedMessage =
    { message: Message
      origin: MessageOrigin }

[<RequireQualifiedAccess>]
type RequestContext =
    | Message of MessageOrigin
    | PrepareRewind of editorVersion: int64 * text: string
    | RestorePrompt of InputDraft
    | RecordText of displayId: string
    | ConversationBody of displayId: string
    | RoomCandidates of append: bool
    | RoomProfile of draft: int
    | ChannelAnswer of channelId: string
    | UnconfirmedChannelPost
    | QuickSetupSave of provider: string * model: string
    | SettingsRead of panel: PanelKind
    | CapabilitySearch of followUp: string option
    | DetailSettingsSave of selectRow: string option
    | SaveDefaultAfterBind of version: string * section: ConfigurationSection
    | ChatDefaultSave of DefaultSaveSection
    | Configuration
    | SessionMetadata
    | Default

type PendingRequest =
    {
        target: string
        panelScope: PanelId option
        context: RequestContext
        /// Latest request for this operation and source; older receipts still retire independently.
        current: bool
        request: Request
    }

    member this.operation =
        match this.context with
        | RequestContext.Configuration -> ClientOperation.Configuration
        | RequestContext.SessionMetadata -> ClientOperation.SessionMetadata
        | RequestContext.ChannelAnswer _ -> ClientOperation.ChannelAnswer
        | _ -> ClientOperation.ofRequest this.request

    member this.messageOrigin =
        match this.context with
        | RequestContext.Message origin -> origin
        | _ -> MessageOrigin.Composer

    member this.recordRead =
        match this.request, this.context with
        | Request.ReadHistory(_, { view = HistoryReadView.RecordText(record, field, range) }),
          (RequestContext.RecordText entry | RequestContext.ConversationBody entry) ->
            Some
                { source = { record = record; entry = entry }
                  field = field
                  offset = range.offset }
        | _ -> None

type PendingAttachment =
    { id: string
      path: string
      label: string }

type AttachmentRead =
    { id: string
      target: string
      discard: bool }

type RecoveredDraft =
    { surface: ActiveSurface
      editor: TextEditor
      attachments: PendingAttachment list
      admission: AdmissionState }

[<RequireQualifiedAccess>]
type SubmittedPrompt =
    | Text of text: string * attachments: PendingAttachment list
    | Editor of editor: TextEditor * clearedVersion: int64 option * attachments: PendingAttachment list

    member this.attachments =
        match this with
        | SubmittedPrompt.Text(_, attachments)
        | SubmittedPrompt.Editor(_, _, attachments) -> attachments

[<RequireQualifiedAccess>]
type PromptDraft =
    | Submitted of surface: ActiveSurface * SubmittedPrompt
    | Recovered of RecoveredDraft

[<RequireQualifiedAccess>]
type DraftToolBaseline =
    | Pending
    | Inherited of string list
    | TooLarge

type CapabilityView =
    { query: string
      entries: CapabilityEntry list
      cursor: string option
      sessionId: string option
      baseline: DraftToolBaseline
      status: CapabilityStatus
      notice: string option }

type DraftSetup =
    { profile: string option
      profilePermissionMode: SessionPermissionMode option
      rawPrompt: bool option
      instructions: string option
      tools: string list option
      permissionMode: SessionPermissionMode option }

module DraftSetup =
    let empty =
        { profile = None
          profilePermissionMode = None
          rawPrompt = None
          instructions = None
          tools = None
          permissionMode = None }

type ConversationOptions =
    { provider: BindingChoice
      model: BindingChoice
      effort: BindingChoice }

type DraftConversation =
    { setup: DraftSetup
      options: ConversationOptions }

type BoundConversation =
    { session: string
      options: ConversationOptions
      permissionMode: SessionPermissionMode option }

[<RequireQualifiedAccess>]
type Conversation =
    | Draft of DraftConversation
    | Bound of BoundConversation

/// Focus and reading state are client values, independent of rendered controls.
type ConversationState =
    { binding: Conversation
      previousPermissionMode: SessionPermissionMode option
      workdir: string
      gitBranchCache: (string * string option * string option) option
      gitBranchRequest: (string * string * string option) option
      items: Map<string, ClientItem>
      displayOrder: ImmutableList<string>
      cursor: string option
      historyLoaded: bool
      historyThrough: int64 option
      historyRequest: (string * HistoryTarget option) option
      desiredHistoryTarget: HistoryTarget option
      reveal: HistoryTarget option
      expanded: Set<string>
      shellMode: bool
      shareShell: bool
      shellRunning: string option
      shellPending: bool
      shellHistory: string list
      shellInputs: Map<string, string>
      queued: QueuedMessage list
      attachments: PendingAttachment list
      capabilities: CapabilityView option }

    member this.session =
        match this.binding with
        | Conversation.Draft _ -> None
        | Conversation.Bound bound -> Some bound.session

    member this.setup =
        match this.binding with
        | Conversation.Draft draft -> draft.setup
        | Conversation.Bound bound ->
            { DraftSetup.empty with
                permissionMode = bound.permissionMode }

    member this.options =
        match this.binding with
        | Conversation.Draft draft -> draft.options
        | Conversation.Bound bound -> bound.options

    member this.providerChoice = this.options.provider
    member this.modelChoice = this.options.model
    member this.effortChoice = this.options.effort
    member this.provider = this.providerChoice.value
    member this.model = this.modelChoice.value
    member this.effort = this.effortChoice.value

module ConversationState =
    let private options change (view: ConversationState) =
        { view with
            binding =
                match view.binding with
                | Conversation.Draft draft ->
                    Conversation.Draft
                        { draft with
                            options = change draft.options }
                | Conversation.Bound bound ->
                    Conversation.Bound
                        { bound with
                            options = change bound.options } }

    let providerChoice value =
        options (fun options -> { options with provider = value })

    let modelChoice value =
        options (fun options -> { options with model = value })

    let effortChoice value =
        options (fun options -> { options with effort = value })

    let setup value (view: ConversationState) =
        { view with
            capabilities =
                if view.setup.profile = value.profile then
                    view.capabilities
                else
                    None
            binding =
                match view.binding with
                | Conversation.Draft draft -> Conversation.Draft { draft with setup = value }
                | Conversation.Bound bound ->
                    Conversation.Bound
                        { bound with
                            permissionMode = value.permissionMode } }

    let unbind (view: ConversationState) =
        { view with
            capabilities = if view.session.IsNone then view.capabilities else None
            binding =
                Conversation.Draft
                    { setup = view.setup
                      options = view.options } }

    let bind session (view: ConversationState) =
        { view with
            capabilities =
                if view.session = Some session then
                    view.capabilities
                else
                    None
            binding =
                Conversation.Bound
                    { session = session
                      options = view.options
                      permissionMode = view.setup.permissionMode } }

/// Record revisions determine freshness; first presentation determines live order.
module ConversationItems =
    /// The header of a compaction summary's text, followed by the position it covers.
    let private key (item: ClientItem) =
        item.recordPosition.IsNone, item.recordPosition, (if item.kind = ItemKind.Reasoning then 0 else 1), item.id

    let private merge existing incoming =
        let rec collect existing incoming reversed =
            match existing, incoming with
            | [], remaining
            | remaining, [] -> List.rev reversed @ remaining
            | shown :: rest, added :: tail ->
                if key added < key shown then
                    collect existing tail (added :: reversed)
                else
                    collect rest incoming (shown :: reversed)

        collect existing incoming []

    /// New historical records can fill gaps without reordering already shown items.
    let ordered (view: ConversationState) =
        let existing = view.displayOrder |> Seq.choose view.items.TryFind |> List.ofSeq

        if existing.Length = view.items.Count then
            existing
        else
            let known = Set.ofSeq view.displayOrder

            let incoming =
                view.items
                |> Map.toList
                |> List.choose (fun (id, item) -> if known.Contains id then None else Some item)
                |> List.sortBy key

            merge existing incoming

    let put (item: ClientItem) (view: ConversationState) =
        let order =
            if view.items.ContainsKey item.id then
                view.displayOrder
            elif view.displayOrder.Count = view.items.Count then
                view.displayOrder.Add item.id
            else
                (ordered view |> Seq.map _.id |> ImmutableList.CreateRange).Add item.id

        let items = view.items.Add(item.id, item)

        { view with
            items = items
            displayOrder = order }

    let remove ids (view: ConversationState) =
        { view with
            items = view.items |> Map.filter (fun id _ -> not (Set.contains id ids))
            displayOrder = view.displayOrder.RemoveAll(fun id -> Set.contains id ids) }

    /// Merge a whole page once; existing display slots never move.
    let mergeHistory items (view: ConversationState) =
        let updated = { view with items = items }

        { updated with
            displayOrder = ordered updated |> Seq.map _.id |> ImmutableList.CreateRange }

    let rename oldId newId (view: ConversationState) =
        match view.items.TryFind oldId with
        | None -> view
        | Some item ->
            { view with
                items =
                    view.items
                        .Remove(oldId)
                        .Add(newId, view.items.TryFind newId |> Option.defaultValue { item with id = newId })
                displayOrder =
                    view.displayOrder
                    |> Seq.map (fun id -> if id = oldId then newId else id)
                    |> Seq.distinct
                    |> ImmutableList.CreateRange }

type ClientFocus =
    { key: string option
      region: FocusRegion }

    member this.composerControl = this.key |> Option.bind ComposerControl.tryOfKey

[<RequireQualifiedAccess>]
type FocusIntent =
    | Unchanged
    | PanelOpened of PanelKind
    | Return of ClientFocus * preserveScroll: bool
    | Composer
    | ComposerMode
    | OmniOpened
    | OmniClosed
    | StageVisibility of hidden: bool

type SearchReturn =
    { target: string
      bookmark: TranscriptBookmark
      expanded: Set<string> }

type FocusReturn =
    { surface: ClientFocus option
      omni: ClientFocus option
      avatarOverlay: ClientFocus option
      search: SearchReturn option }

module FocusReturns =
    let empty =
        { surface = None
          omni = None
          avatarOverlay = None
          search = None }

    let surface (returns: FocusReturn) = returns.surface
    let omni (returns: FocusReturn) = returns.omni
    let avatarOverlay (returns: FocusReturn) = returns.avatarOverlay
    let search (returns: FocusReturn) = returns.search
    let setSurface value (returns: FocusReturn) = { returns with surface = value }
    let setOmni value (returns: FocusReturn) = { returns with omni = value }
    let setAvatarOverlay value (returns: FocusReturn) = { returns with avatarOverlay = value }
    let setSearch value (returns: FocusReturn) = { returns with search = value }

type ClipboardPending =
    { operation: string
      target: string
      selection: (ReaderKey * TranscriptState) option }

[<RequireQualifiedAccess>]
type StagePreferenceEdit =
    | CyclePmxDisplay
    | SetCompanionDisplay of CellDisplay
    | SetCompanionCharacter of string
    | ToggleColor

[<RequireQualifiedAccess>]
type PreferenceSaveOrigin =
    | Config of panelScope: PanelId option
    | Stage

type PreferencesPending =
    { operation: string
      target: string
      preferences: ClientPreferences
      origin: PreferenceSaveOrigin
      queuedBackdropDim: (int * PanelId option) option }

    member this.backdropDim =
        this.queuedBackdropDim
        |> Option.map fst
        |> Option.defaultValue this.preferences.backdropDim

[<RequireQualifiedAccess>]
type SessionDestination =
    | Panel of PanelKind
    | Call of string

[<RequireQualifiedAccess>]
type SpatialNavigation =
    | Back
    | EmptyBack
    | Forward
    | Previous
    | Next

[<RequireQualifiedAccess>]
type ClientAction =
    | SearchSessions of cursor: string option
    | OpenBrowserSession of string
    | SearchHistory of cursor: string option
    | AppendQuestionAnswer of session: string * question: string * text: string
    | SubmitQuestionAnswer of session: string * question: string
    | SubmitSessionTitle
    | OpenLink of string
    | OpenConversationLink of session: string * target: string
    | OpenModelSettings
    | FocusPanelFilter of PanelField
    | FocusPanelList of PanelListSlot
    | StepSetupDialect of int
    | SaveQuickSetup
    | RefreshAvailableModels
    | SelectSetupModel of string
    | ReloadSettings
    | OpenSettingChoice of PanelField
    | ChoicePicker of ChoicePickerAction
    | SubmitBackdropDim
    | OpenAvatarSettings of AvatarSettingField
    | ModelPicker of ModelPickerAction
    | Detail of DetailAction
    | Channel of ChannelAction
    | OpenChannelSession of string
    | ReturnToRoomOrParent
    | Navigate of SpatialNavigation
    | PostRoomNote
    | ChannelContinue
    | ChannelQuestion of int
    | OpenRoomQuestion of session: string
    | SelectRoomAnswer of session: string * question: string * optionId: string
    | BrowseTools
    | BrowseSetting of PanelField
    | PathPicker of PathPickerAction
    | SearchCapabilities
    | ToggleTool of string
    | StartEmptyDraftTools
    | StepSetting of PanelField * int
    | PanelGesture of scope: PanelId * actions: ClientAction list
    | AnswerQuestion of session: string * question: string * text: string
    | NewSession of string
    | SelectSession of string
    | VisitSession of session: string * destination: SessionDestination
    | OpenPanel of PanelKind
    | OpenWorkspaceRooms
    | OpenWorkspaceSessions
    | OpenAttention
    | OpenCall of string
    | InspectConversationItem of id: string
    | Escape
    | HandleInterrupt
    | DismissOrInterrupt
    | AppendToComposer of target: string * text: string
    | JumpToLatest
    | FocusRegion of FocusRegion
    | SetEditor of key: EditorKey * editor: TextEditor
    | RewindPrompt of input: string
    | ForkConversation
    | ForkBeforePrompt of string
    | ConfirmCloseSession
    | ComposerEnter
    | ComposerTab
    | ComposerDismiss
    | ComposerBackspace
    | OpenExternalEditor
    | OpenPanelExternalEditor of PanelField
    | PasteImage
    | RemoveAttachment of id: string
    | ComposerDelete
    | ComposerVertical of delta: int * textColumns: int
    | CopyComposerSelection
    | RetryFrameCopy
    | PasteComposerText of string
    | SetExiting of bool
    | SetReader of key: ReaderKey * reader: TranscriptState
    | Reader of key: ReaderKey * action: ReaderAction
    | OpenOmniPalette
    | ToggleOmniPalette
    | ToggleTodo of session: string
    | SetOmniEditor of TextEditor
    | MoveOmni of int
    | AcceptOmni of ClientAction option
    | AcceptSlash of ClientAction
    | SearchPromptHistory
    | MovePromptSearch of int
    | UsePromptHistory of string option
    | CloseOmniPalette
    | MoveSlash of int
    | RevealSearchResult of HistoryTarget
    | ReturnToSearch
    | TypeComposerText of string
    | InsertComposerText of string
    | InsertComposerBatch of string
    | UpdatePanel of owner: PanelOwner * PanelAction
    | ClosePanel
    | RetryPending of id: string
    | RestoreRecovered of id: string
    | RefreshSelectedSessionMetadata
    | RefreshGitBranch
    | CopyRecovered of id: string
    | RefreshCapabilities of query: string * cursor: string option
    | LoadHistory of cursor: string option * around: HistoryTarget option
    | LoadRecordText of displayId: string * field: RecordField
    | ToggleDetails of string
    | SetBinding of workdir: string option * model: string option * effort: string option
    | SetShellMode of bool
    | SetShellSharing of bool
    | StopAgent
    | CompactContext of focus: string option
    | AskSideQuestion of string
    | CyclePermissionMode
    | TogglePlanMode
    /// Replaces the `@query` being typed with `@path `.
    | CompleteReference of path: string
    | CopyLatest
    | CopySelection of readerKey: ReaderKey
    | CopyItem of displayId: string * content: CopyContent
    | Copy of string
    | Notice of string
    | Progress of string
    | DismissNotice
    | Reconnect
    | ClearStage
    | EnableCompanion of CompanionOptions
    | EnableAvatar of AvatarOptions
    | DisableAvatar of string
    | AvatarNotice of string
    | Avatar of AvatarAction
    | EditStagePreferences of StagePreferenceEdit
    | PanAvatar of columns: int * rows: int * dx: int * dy: int
    | Quit
    /// Leave the background host; with `stop`, first stop the work of every running Session.
    | Leave of stop: bool
    | QuitAgent

type OmniPaletteState =
    { editor: TextEditor
      selectedAction: ClientAction option }

module internal OmniPaletteState =
    let create () =
        { editor = TextEditor()
          selectedAction = None }

module internal EmptyEditor =
    let value = TextEditor()

type PromptSearchState =
    { original: TextEditor
      key: EditorKey
      selected: string option }

type TerminalInteractionState =
    { backtrackPrimed: bool
      clipboardPending: ClipboardPending option
      frameCopyRetry: (string * string) option
      attachmentRead: AttachmentRead option
      terminal: UiInteractionState
      editors: Map<EditorKey, TextEditor>
      exiting: bool
      avatar: AvatarInteraction option
      omniPalette: OmniPaletteState option
      slashIndex: int
      todoExpanded: bool
      slashDismissed: string option
      readers: Map<ReaderKey, TranscriptState>
      historySearch: PromptSearchState option
      historyPositions: Map<EditorKey, string array * int>
      focusReturns: FocusReturn
      focusIntent: FocusIntent
      referenceOrigin: (string * int) option }

    /// The stored reader, or an empty reader that has not been presented.
    member this.reader key =
        this.readers.TryFind key |> Option.defaultWith (fun () -> TranscriptState())

    /// The stored editor, or one shared empty editor whose revision stays stable.
    member this.editor key =
        this.editors.TryFind key |> Option.defaultValue EmptyEditor.value

module TerminalInteractionState =
    let empty =
        { backtrackPrimed = false
          clipboardPending = None
          frameCopyRetry = None
          attachmentRead = None
          terminal = UiInteractionState.Empty
          editors = Map.empty
          exiting = false
          avatar = None
          omniPalette = None
          slashIndex = 0
          todoExpanded = false
          slashDismissed = None
          readers = Map.empty
          historySearch = None
          historyPositions = Map.empty
          focusReturns = FocusReturns.empty
          focusIntent = FocusIntent.Unchanged
          referenceOrigin = None }

type TurnTiming =
    { startedMs: int64
      stepStartedMs: int64 }

type DirectorTurn =
    { startedMs: int64
      tools: Set<string>
      failed: bool
      answered: bool
      boundaryKnown: bool }

type DirectorCompaction =
    { requestId: string
      afterPosition: int64 option }

[<RequireQualifiedAccess>]
type DirectorConnection =
    | Initial
    | Observing of staleCalls: Set<string>
    | AwaitingRefresh of previous: SessionSnapshot option * staleCalls: Set<string>

type DirectorSignals =
    { session: string option
      connection: DirectorConnection
      turn: DirectorTurn option
      compaction: DirectorCompaction option
      hasError: bool
      streamingChunks: int
      completedTurns: int
      completedCompactions: int
      lastTurnDurationSeconds: float
      lastTurnToolCount: int
      lastModelActivityMs: int64 option }

module DirectorSignals =
    let empty =
        { session = None
          connection = DirectorConnection.Initial
          turn = None
          compaction = None
          hasError = false
          streamingChunks = 0
          completedTurns = 0
          completedCompactions = 0
          lastTurnDurationSeconds = 0.
          lastTurnToolCount = 0
          lastModelActivityMs = None }

type ClientSnapshot =
    {
        active: ActiveSurface
        windowFocused: bool
        nowMs: int64
        turnTimings: Map<string, TurnTiming>
        director: DirectorSignals
        liveSessions: Set<string>
        lastSession: string
        channelReturn: ChannelReturn option
        channels: Map<string, ChannelView>
        roomSummaries: RoomSummary list
        roomListError: string option
        deletedRooms: Set<string>
        subscribedChannel: string option
        channelOpenVersion: int64
        channelQuestion: (string * string) option
        roomAnswerOptions: Map<string * string * string, string>
        requestPrefix: string
        requestSequence: int64
        panelSequence: int64
        workdir: string
        conversations: Map<string, ConversationState>
        /// Conversation owners enqueue presentation work; the complete transition drains it.
        presentationUpdates: Set<string>
        sessionInstance: string option
        host: HostSnapshot option
        hostStatus: HostStatusSnapshot option
        sessions: Map<string, SessionSnapshot>
        /// Messages and tasks read for each Session ID; display items derive from them.
        records: Map<string, SessionRecords>
        pending: Map<string, PendingRequest>
        messageOrder: string list
        drafts: Map<string, PromptDraft>
        metadataRefresh: string list
        recordProgress: Map<string * RetainedEntry * RecordField, int64 * ClientText>
        pendingCopy: PendingCopy option
        conversationDefaults: SettingsSnapshot option
        companionCharacter: string option
        companionPacks: string list
        preferences: ClientPreferences
        preferencesPending: PreferencesPending option
        panel: ClientPanel option
        coveredPanels: (ClientPanel * ClientFocus) list
        interaction: TerminalInteractionState
        connected: bool
        feedback: ClientFeedback
        attention: Set<string>
    }

    member this.selected =
        match this.active with
        | ActiveSurface.Session key -> key
        | ActiveSurface.Channel _ -> this.lastSession

    member this.activeChannel =
        match this.active with
        | ActiveSurface.Channel cid -> this.channels.TryFind cid
        | ActiveSurface.Session _ -> None

    member this.readerKey =
        match this.active with
        | ActiveSurface.Session key -> ReaderKey.Conversation key
        | ActiveSurface.Channel cid -> ReaderKey.Channel cid

    member this.recoveredDrafts =
        this.drafts
        |> Map.toList
        |> List.choose (function
            | id, PromptDraft.Recovered draft -> Some(id, draft)
            | _ -> None)

    member this.notice = this.feedback.notice

    member this.focusOrigin =
        { key =
            if this.interaction.terminal.FocusedKey = "" then
                None
            else
                Some this.interaction.terminal.FocusedKey
          region = FocusRegion.ofKey this.interaction.terminal.FocusedRegion }

[<RequireQualifiedAccess>]
type ClientEvent =
    | Act of ClientAction
    | LoadConfiguration
    | LoadInitialSession
    | Received of Notification
    | TerminalFocusChanged of bool
    | Tick
    | ConfirmationExpired of int64
    | ChannelSubscriptionFailed of channelId: string * ProtocolProblem
    | Disconnected of string
    | Reconnected
    /// Local paths found for a reference query, relative to the conversation's working directory.
    | PathsFound of id: string * paths: string list
    | PathPickerRead of id: string * Result<PathPickerReadResult, string>
    | FrameCopyRetryChanged of (string * string) option
    | ClipboardBusy of target: string
    | ClipboardStarted of operation: string * target: string * selection: (ReaderKey * TranscriptState) option
    | ClipboardFinished of operation: string * target: string * result: Result<ClipboardDelivery, string>
    | ExternalEditFinished of ExternalEditTarget * baseVersion: int64 * Result<string, string>
    | AttachmentRead of id: string * Result<PendingAttachment option, string>
    | ShellOutput of target: string * id: string * text: string
    | ShellFinished of target: string * id: string * share: bool * result: ShellResult
    | GitBranchRead of target: string * id: string * directory: string * branch: string option
    | CompanionResolved of string option
    | CompanionPacksDiscovered of string list
    | PreferencesLoaded of Result<ClientPreferences, string>
    | PreferencesSaved of operation: string * result: Result<unit, string>

[<RequireQualifiedAccess>]
type ClientEffect =
    /// Lists local paths under a directory whose relative path contains the query.
    | SearchPaths of id: string * target: string * directory: string * query: string * delayMs: int
    | ReadPathPicker of id: string * PathPickerRead
    | Send of Request
    | Copy of target: string * text: string
    | CopyFrameText of text: string
    | CopySelection of readerKey: ReaderKey * snapshot: TranscriptState
    | OpenExternalEditor of ExternalEditTarget * baseVersion: int64 * initialText: string * extension: string
    | ReadAttachment of id: string
    | ReleaseAttachments of paths: string list
    | RunShell of target: string * id: string * directory: string * command: string * share: bool
    | InterruptShell of string
    | ReadGitBranch of target: string * id: string * directory: string
    | Reconnect
    | OpenLink of string
    | FocusNext
    | NotifyAttention of message: string
    | PanAvatar of columns: int * rows: int * dx: int * dy: int
    | SavePreferences of operation: string * preferences: ClientPreferences
    | ApplyAvatar of AvatarOptions option
    | RefreshAvatarOptions of AvatarOptions
    | ReloadCompanionPacks
    | Quit
    | QuitAgent of closeWindow: bool

/// Each retained page has one state record. Navigation and requests hold its identity.
module internal ClientPanels =
    let update transform (state: ClientSnapshot) =
        { state with
            panel = Option.map transform state.panel }

    let private setView view (state: ClientSnapshot) =
        { state with
            interaction =
                { state.interaction with
                    terminal =
                        { state.interaction.terminal with
                            View = view } } }

    let private splitView (panel: ClientPanel) (view: UiViewState) =
        let accepts (key: string) =
            key.StartsWith(panel.name.key + ":", StringComparison.Ordinal)

        let partition values =
            Map.partition (fun key _ -> accepts key) values

        let lists, otherLists = partition view.Lists
        let scrolls, otherScrolls = partition view.Scrolls
        let manual, otherManual = Set.partition accepts view.ManualScrolls
        let horizontal, otherHorizontal = partition view.Horizontal
        let columns, otherColumns = partition view.EditorColumns
        let seen, otherSeen = partition view.EditorSeen

        { Lists = lists
          Scrolls = scrolls
          ManualScrolls = manual
          Horizontal = horizontal
          EditorColumns = columns
          EditorSeen = seen },
        { Lists = otherLists
          Scrolls = otherScrolls
          ManualScrolls = otherManual
          Horizontal = otherHorizontal
          EditorColumns = otherColumns
          EditorSeen = otherSeen }

    let restoreRewindScroll (panel: ClientPanel) (state: ClientSnapshot) =
        match panel.state with
        | PanelState.Rewind(Some origin) ->
            let key = ReaderKey.Conversation panel.owner
            let reader = (state.interaction.reader key).RestoreScroll origin

            { state with
                interaction =
                    { state.interaction with
                        readers = state.interaction.readers.Add(key, reader) } }
        | _ -> state

    let private deactivate (state: ClientSnapshot) =
        match state.panel with
        | None -> state, None
        | Some panel ->
            let retire request =
                match request.context with
                | RequestContext.PrepareRewind _ -> { request with current = false }
                | _ -> request

            let view, remaining = splitView panel state.interaction.terminal.View

            { setView remaining state with
                panel = None
                pending =
                    match panel.request with
                    | Some id -> state.pending |> Map.change id (Option.map retire)
                    | None -> state.pending },
            Some { panel with view = view }

    let private activate panel (state: ClientSnapshot) =
        let view = state.interaction.terminal.View

        let merge left right =
            (left, right) ||> Map.fold (fun acc key value -> Map.add key value acc)

        let next =
            setView
                { Lists = merge view.Lists panel.view.Lists
                  Scrolls = merge view.Scrolls panel.view.Scrolls
                  ManualScrolls = Set.union view.ManualScrolls panel.view.ManualScrolls
                  Horizontal = merge view.Horizontal panel.view.Horizontal
                  EditorColumns = merge view.EditorColumns panel.view.EditorColumns
                  EditorSeen = merge view.EditorSeen panel.view.EditorSeen }
                state

        { next with
            panel = Some { panel with view = UiViewState.Empty }
            interaction =
                { next.interaction with
                    focusIntent = FocusIntent.PanelOpened panel.name } }

    let cover (state: ClientSnapshot) =
        let next, covered = deactivate state

        match covered with
        | None -> state
        | Some panel ->
            let panel =
                match panel.state with
                | PanelState.PathPicker picker when picker.reading.IsSome ->
                    { panel with
                        state = PanelState.PathPicker { picker with reading = None } }
                | _ -> panel

            let focus =
                FocusReturns.omni state.interaction.focusReturns
                |> Option.defaultValue state.focusOrigin

            { next with
                coveredPanels = (panel, focus) :: state.coveredPanels }

    let evictClosedReaders (state: ClientSnapshot) =
        let remaining =
            [ yield! Option.toList state.panel
              for panel, _ in state.coveredPanels -> panel ]
            |> List.map (fun panel -> panel.owner, panel.name)
            |> Set.ofList

        let readers =
            state.interaction.readers
            |> Map.filter (fun key _ ->
                match key with
                | ReaderKey.Panel(owner, kind, _) -> remaining.Contains(owner, kind)
                | _ -> true)

        { state with
            interaction =
                { state.interaction with
                    readers = readers } }

    let restoreReaders (previous: ClientSnapshot) (state: ClientSnapshot) =
        let readers =
            (state.interaction.readers, previous.interaction.readers)
            ||> Map.fold (fun readers key reader ->
                match key with
                | ReaderKey.Panel _ -> readers.Add(key, reader)
                | _ -> readers)

        { state with
            interaction =
                { state.interaction with
                    readers = readers } }
        |> evictClosedReaders

    let private returnFocus (state: ClientSnapshot) =
        FocusReturns.surface state.interaction.focusReturns
        |> Option.defaultValue
            { key = None
              region = FocusRegion.Composer }

    let pop (state: ClientSnapshot) =
        let next, _ = deactivate state

        match state.coveredPanels with
        | (panel, focus) :: rest ->
            let focus =
                if
                    panel.name = PanelKind.Settings
                    && (focus.region <> FocusRegion.Panel || focus.key.IsNone)
                then
                    { key = Some(PanelControlKey.list PanelKind.Settings PanelListSlot.SettingsFields)
                      region = FocusRegion.Panel }
                else
                    focus

            let next = activate panel { next with coveredPanels = rest }

            { next with
                interaction =
                    { next.interaction with
                        focusIntent = FocusIntent.Return(focus, true) } }
            |> evictClosedReaders
        | [] ->
            { next with
                interaction =
                    { next.interaction with
                        focusIntent = FocusIntent.Return(returnFocus state, false)
                        focusReturns = FocusReturns.setSurface None next.interaction.focusReturns } }
            |> evictClosedReaders

    let showConversation state =
        let state =
            [ yield! Option.toList state.panel
              for panel, _ in state.coveredPanels -> panel ]
            |> List.fold (fun current panel -> restoreRewindScroll panel current) state

        let next, _ = deactivate state

        { next with
            coveredPanels = []
            interaction =
                { next.interaction with
                    focusIntent =
                        match next.interaction.focusIntent with
                        | FocusIntent.Composer -> FocusIntent.Composer
                        | _ when state.panel.IsSome || not state.coveredPanels.IsEmpty ->
                            FocusIntent.Return(returnFocus state, false)
                        | intent -> intent
                    focusReturns =
                        next.interaction.focusReturns
                        |> FocusReturns.setSurface None
                        |> FocusReturns.setSearch None } }
        |> evictClosedReaders

    let switch page (state: ClientSnapshot) =
        let next =
            if (FocusReturns.search state.interaction.focusReturns).IsSome then
                showConversation state
            else
                let state =
                    state.panel
                    |> Option.fold (fun current panel -> restoreRewindScroll panel current) state

                deactivate state |> fst |> evictClosedReaders

        let next =
            if
                state.panel.IsNone
                && next.coveredPanels.IsEmpty
                && (FocusReturns.surface next.interaction.focusReturns).IsNone
                && state.interaction.focusIntent <> FocusIntent.Composer
            then
                let origin =
                    FocusReturns.omni state.interaction.focusReturns
                    |> Option.defaultValue state.focusOrigin

                { next with
                    interaction =
                        { next.interaction with
                            focusReturns = FocusReturns.setSurface (Some origin) next.interaction.focusReturns } }
            else
                next

        let sequence = state.panelSequence + 1L
        activate (ClientPanel.create (PanelId sequence) state.selected page) { next with panelSequence = sequence }

    let openPanel page state = switch page (cover state)

    let map transform (state: ClientSnapshot) =
        { state with
            panel = state.panel |> Option.map transform
            coveredPanels = state.coveredPanels |> List.map (fun (panel, focus) -> transform panel, focus) }

    let mapConfiguration transform state =
        map
            (fun panel ->
                match panel.state with
                | PanelState.QuickSetup _
                | PanelState.Settings _
                | PanelState.ModelPicker _
                | PanelState.SettingsDetail _ -> transform panel
                | _ -> panel)
            state

    let exists predicate (state: ClientSnapshot) =
        Option.exists predicate state.panel
        || List.exists (fst >> predicate) state.coveredPanels

    let dismissCovered scope updateParent (state: ClientSnapshot) =
        match state.coveredPanels |> List.tryFindIndex (fun (panel, _) -> panel.scope = scope) with
        | Some index ->
            let above, dismissed = List.splitAt index state.coveredPanels

            let below =
                match List.tail dismissed with
                | (parent, focus) :: rest -> (updateParent parent, focus) :: rest
                | [] -> []

            { state with
                coveredPanels = above @ below }
            |> evictClosedReaders
        | None -> state

    let matchesRequest (pending: PendingRequest) id (panel: ClientPanel) =
        pending.panelScope = Some panel.scope
        && panel.owner = pending.target
        && panel.request = Some id

    let reply pending id transform state =
        map
            (fun panel ->
                if matchesRequest pending id panel then
                    transform panel
                else
                    panel)
            state

    let complete pending id state =
        reply pending id (fun panel -> { panel with request = None }) state
