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

    let snapshot (session: SessionDetail) = name session.title session.preview

    let listed (entry: SessionListEntry) =
        name entry.snapshot.title entry.snapshot.preview

[<RequireQualifiedAccess>]
type BindingChoice =
    | Inherited of string option
    | Explicit of string
    | Cleared

    member this.value =
        match this with
        | BindingChoice.Cleared -> None
        | BindingChoice.Inherited value -> value
        | BindingChoice.Explicit value -> Some value

    member this.patch =
        match this with
        | BindingChoice.Inherited _ -> None
        | BindingChoice.Explicit value -> Some(Some value)
        | BindingChoice.Cleared -> Some None

    member this.explicitValue = Option.flatten this.patch

    static member effort value =
        value
        |> Option.map BindingChoice.Explicit
        |> Option.defaultValue BindingChoice.Cleared

    member this.withDefault value =
        match this with
        | BindingChoice.Inherited _ -> BindingChoice.Inherited value
        | BindingChoice.Cleared
        | BindingChoice.Explicit _ -> this

    member this.choose value =
        value |> Option.map BindingChoice.Explicit |> Option.defaultValue this

/// Storage identity and optional display entry are separate coordinates.
type HistoryTarget =
    {
        record: RecordId
        entry: string option
    }

    static member recordOnly record = { record = record; entry = None }
    static member displayed record entry = { record = record; entry = Some entry }

[<RequireQualifiedAccess>]
type ExternalEditTarget =
    | Composer of EditorKey
    | Panel of scope: PanelId * field: FormField * origin: ActiveSurface

[<NoComparison>]
type GroupReturn =
    {
        groupId: string
        session: string
        bookmark: TranscriptBookmark
    }

[<NoComparison>]
type GroupStream =
    {
        handle: string
        text: ClientText
        utf8Bytes: int64
    }

[<NoComparison>]
type GroupView =
    {
        order: GroupOrder
        note: bool
        snapshot: GroupSnapshot
        messages: Map<int64, GroupMessage>
        answerOptions: Map<string * string, string>
        streams: Map<string, GroupStream>
        syncedThrough: int64
        historyRequest: string option
    }

[<RequireQualifiedAccess>]
[<NoComparison>]
type GroupDirectoryEntry =
    | Listed of GroupSummary * GroupView option
    | Viewed of GroupView
    | Unlisted of GroupView
    | Deleted

    member this.view =
        match this with
        | GroupDirectoryEntry.Listed(_, view) -> view
        | GroupDirectoryEntry.Viewed view
        | GroupDirectoryEntry.Unlisted view -> Some view
        | GroupDirectoryEntry.Deleted -> None

    member this.summary =
        match this with
        | GroupDirectoryEntry.Listed(row, _) -> Some row
        | GroupDirectoryEntry.Viewed view -> Some(GroupSummary.ofSnapshot view.snapshot)
        | _ -> None

    member this.mapView change =
        match this with
        | GroupDirectoryEntry.Listed(row, view) -> GroupDirectoryEntry.Listed(row, Option.map change view)
        | GroupDirectoryEntry.Viewed view -> GroupDirectoryEntry.Viewed(change view)
        | GroupDirectoryEntry.Unlisted view -> GroupDirectoryEntry.Unlisted(change view)
        | GroupDirectoryEntry.Deleted -> this

type GroupListRead =
    {
        members: Set<string>
        changed: Set<string>
    }

    static member Empty =
        {
            members = Set.empty
            changed = Set.empty
        }

[<RequireQualifiedAccess>]
[<NoComparison>]
type PanelPage =
    | Hub of HubModel
    | GroupEditor of GroupDetail
    | Question of QuestionModel
    | Settings of SettingsModel
    | ModelPicker of ModelPickerModel
    | ChoicePicker of ChoicePickerState
    | BackdropDim of TextEditor
    | SettingsDetail of ConfigDetailModel
    | Profiles of ProfilesModel
    | ProfileDetail of ProfileForm
    | PathPicker of PathPickerState
    | Tools of ToolsModel
    | Status of StatusPanelState
    | Rename of RenameState
    | Close
    | Leave
    | Btw of BtwState
    | Context of ContextBreakdownSnapshot option
    | Call of CallPanelState
    | Item of ItemPanelState
    | Alerts
    | Rewind of RewindState
    | Search of SearchState

    member this.kind =
        match this with
        | PanelPage.Hub _ -> PanelKind.Hub
        | PanelPage.GroupEditor _ -> PanelKind.GroupEditor
        | PanelPage.Question _ -> PanelKind.Question
        | PanelPage.Settings _ -> PanelKind.Settings
        | PanelPage.SettingsDetail _ -> PanelKind.SettingsDetail
        | PanelPage.Profiles _ -> PanelKind.Profiles
        | PanelPage.ProfileDetail _ -> PanelKind.ProfileDetail
        | PanelPage.ModelPicker _ -> PanelKind.ModelPicker
        | PanelPage.ChoicePicker _ -> PanelKind.ChoicePicker
        | PanelPage.BackdropDim _ -> PanelKind.BackdropDim
        | PanelPage.PathPicker _ -> PanelKind.PathPicker
        | PanelPage.Tools _ -> PanelKind.Tools
        | PanelPage.Status _ -> PanelKind.Status
        | PanelPage.Rename _ -> PanelKind.Rename
        | PanelPage.Close -> PanelKind.Close
        | PanelPage.Leave -> PanelKind.Leave
        | PanelPage.Btw _ -> PanelKind.Btw
        | PanelPage.Context _ -> PanelKind.Context
        | PanelPage.Call _ -> PanelKind.Call
        | PanelPage.Item { mode = ItemMode.Actions } -> PanelKind.Item
        | PanelPage.Item { mode = ItemMode.Diagnostics } -> PanelKind.Diagnostics
        | PanelPage.Alerts -> PanelKind.Notice
        | PanelPage.Rewind _ -> PanelKind.Rewind
        | PanelPage.Search _ -> PanelKind.Search

    member this.surface =
        match this with
        | PanelPage.Hub _
        | PanelPage.GroupEditor _ -> PanelSurface.Sheet
        | PanelPage.Question _ -> (PanelSurface.Dock None)
        | PanelPage.ModelPicker _
        | PanelPage.ChoicePicker _
        | PanelPage.BackdropDim _ -> (PanelSurface.Dock None)
        | PanelPage.Settings _
        | PanelPage.SettingsDetail _
        | PanelPage.Profiles _
        | PanelPage.ProfileDetail _
        | PanelPage.PathPicker _
        | PanelPage.Tools _ -> PanelSurface.Sheet
        | PanelPage.Status _ -> StatusPanelState.surface
        | PanelPage.Rename _
        | PanelPage.Close
        | PanelPage.Leave -> Dialogs.compact
        | PanelPage.Btw _ -> Dialogs.Btw.surface
        | PanelPage.Rewind _ -> RewindState.surface
        | PanelPage.Context _
        | PanelPage.Call _
        | PanelPage.Item { mode = ItemMode.Diagnostics }
        | PanelPage.Alerts
        | PanelPage.Search _ -> PanelSurface.Sheet
        | PanelPage.Item { mode = ItemMode.Actions } -> PanelSurface.Dock None

    member this.meta =
        match this with
        | PanelPage.Status _ -> StatusPanelState.meta
        | PanelPage.Rewind local -> RewindState.meta local
        | PanelPage.Context _
        | PanelPage.Call _
        | PanelPage.Item { mode = ItemMode.Diagnostics }
        | PanelPage.Alerts
        | PanelPage.Search _ ->
            { PanelMeta.standard with
                transcriptOverlay = TranscriptOverlay.Cover
            }
        | PanelPage.Close -> Dialogs.Close.meta
        | PanelPage.Leave -> Dialogs.Leave.meta
        | PanelPage.ProfileDetail { mode = ProfileDetail.ConfirmDelete _ } ->
            { PanelMeta.standard with
                destructive = true
                transcriptOverlay = TranscriptOverlay.Cover
            }
        | PanelPage.Hub local ->
            { PanelMeta.standard with
                destructive = local.confirmation.IsSome
                transcriptOverlay = TranscriptOverlay.Cover
            }
        | PanelPage.GroupEditor detail ->
            { PanelMeta.standard with
                destructive =
                    match detail with
                    | GroupDetail.ConfirmDelete _ -> true
                    | _ -> false
                transcriptOverlay = TranscriptOverlay.Cover
            }
        | PanelPage.Settings _
        | PanelPage.SettingsDetail _
        | PanelPage.Profiles _
        | PanelPage.ProfileDetail _
        | PanelPage.PathPicker _
        | PanelPage.Tools _ ->
            { PanelMeta.standard with
                transcriptOverlay = TranscriptOverlay.Cover
            }
        | _ -> PanelMeta.standard

[<RequireQualifiedAccess>]
type ListInput<'command> =
    | Select of string
    | Invoke of 'command

[<RequireQualifiedAccess>]
[<NoComparison>]
type PanelMsg =
    | SelectQuestionOption of string
    | Status of StatusMsg
    | Rename of RenameMsg
    | Close of CloseMsg
    | Leave of LeaveMsg
    | Btw of BtwMsg
    | Context of ContextMsg
    | Item of ItemMsg
    | Alerts of AlertsMsg
    | Rewind of RewindMsg
    | Search of SearchMsg
    | Config of ListInput<SettingsMsg>
    | ConfigDetail of ListInput<DetailAction>
    | BackdropDim of BackdropDimMsg
    | SelectModel of ModelSelection option
    | ModelPicker of ModelPickerMsg
    | Profiles of ListInput<DetailAction>
    | Tools of ListInput<ToolsMsg>
    | PathPicker of PathPickerAction
    | ChoicePicker of ChoicePickerAction
    | Read of ReaderSlot * ReaderAction

[<RequireQualifiedAccess>]
type PanelNotice =
    | Info of string
    | Attention of string

    member this.text =
        match this with
        | PanelNotice.Info text
        | PanelNotice.Attention text -> text

/// Navigation metadata is shared; each panel variant owns its accepted data.
[<NoComparison>]
type ClientPanel =
    {
        scope: PanelId
        view: UiViewState
        owner: string
        state: PanelPage
        request: string option
        notice: PanelNotice option
    }

    member this.name = this.state.kind
    member this.keyScope: PanelKeyScope = { id = this.scope }

    member internal this.ControlKey local =
        let scope = this.keyScope
        scope.key local

    member this.listViewKey(list: PanelList) = this.ControlKey list.terminalKey


    member this.editors =
        match this.state with
        | PanelPage.Settings model -> model.fields
        | PanelPage.SettingsDetail model -> model.fields
        | PanelPage.ProfileDetail model -> model.fields
        | _ -> Map.empty

    member this.tryEditor field =
        match this.state, field with
        | PanelPage.GroupEditor(GroupDetail.Edit model), FormField.Group field -> model.fields.TryFind field
        | PanelPage.Hub model, FormField.HubQuery -> Some model.filter
        | PanelPage.ModelPicker model, FormField.ModelFilter -> Some model.filter
        | PanelPage.Settings model, FormField.SettingsFilter -> Some model.filter
        | PanelPage.Tools model, FormField.CapabilityQuery -> Some model.filter
        | PanelPage.Profiles model, FormField.ProfileFilter -> Some model.filter
        | PanelPage.PathPicker model, FormField.PathFilter -> Some model.filter
        | PanelPage.BackdropDim editor, FormField.BackdropDim -> Some editor
        | PanelPage.ModelPicker model, FormField.CustomModel -> model.customModel |> Option.map snd
        | _ -> this.editors.TryFind field

    member this.settingField =
        match this.state with
        | PanelPage.ModelPicker { customModel = Some _ } -> Some FormField.CustomModel
        | _ -> None

    member this.sessions =
        match this.state with
        | PanelPage.Hub browser -> Some browser
        | _ -> None

    member this.sessionPage = this.sessions |> Option.bind _.page |> Option.map snd

module ClientPanel =
    let create scope owner state =
        {
            scope = scope
            view = UiViewState.Empty
            owner = owner
            state = state
            request = None
            notice = None
        }

    let withRequest request panel = { panel with request = request }

    let updateSessions update panel =
        match panel.state with
        | PanelPage.Hub browser ->
            { panel with
                state = PanelPage.Hub(update browser)
            }
        | _ -> panel

    let withEditors editors panel =
        match panel.state with
        | PanelPage.Settings model ->
            { panel with
                state = PanelPage.Settings { model with fields = editors }
            }
        | PanelPage.SettingsDetail model ->
            { panel with
                state = PanelPage.SettingsDetail { model with fields = editors }
            }
        | PanelPage.ProfileDetail model ->
            { panel with
                state = PanelPage.ProfileDetail { model with fields = editors }
            }
        | _ -> panel

    let withEditor field editor panel =
        match panel.state, field with
        | PanelPage.GroupEditor(GroupDetail.Edit model), FormField.Group field ->
            { panel with
                state =
                    PanelPage.GroupEditor(
                        GroupDetail.Edit
                            { model with
                                fields = model.fields.Add(field, editor)
                            }
                    )
            }
        | PanelPage.Hub model, FormField.HubQuery ->
            { panel with
                state = PanelPage.Hub { model with filter = editor }
            }
        | PanelPage.ModelPicker model, FormField.ModelFilter ->
            { panel with
                state =
                    PanelPage.ModelPicker
                        { model with
                            filter = editor
                            customModel = None
                        }
            }
        | PanelPage.Settings model, FormField.SettingsFilter ->
            { panel with
                state = PanelPage.Settings { model with filter = editor }
            }
        | PanelPage.Tools model, FormField.CapabilityQuery ->
            { panel with
                state = PanelPage.Tools { model with filter = editor }
            }
        | PanelPage.Profiles model, FormField.ProfileFilter ->
            { panel with
                state = PanelPage.Profiles { model with filter = editor }
            }
        | PanelPage.PathPicker model, FormField.PathFilter ->
            { panel with
                state = PanelPage.PathPicker { model with filter = editor }
            }
        | PanelPage.BackdropDim _, FormField.BackdropDim ->
            { panel with
                state = PanelPage.BackdropDim editor
            }
        | PanelPage.ModelPicker model, FormField.CustomModel ->
            let provider = model.customModel |> Option.bind fst

            { panel with
                state =
                    PanelPage.ModelPicker
                        { model with
                            customModel = Some(provider, editor)
                        }
            }
        | _ -> withEditors (panel.editors.Add(field, editor)) panel

    let reconcileModelPicker (settings: SettingsSnapshot) panel =
        match panel.state with
        | PanelPage.ModelPicker model when
            model.customModel
            |> Option.bind fst
            |> Option.exists (fun provider ->
                settings.config.providers |> Option.forall (Map.containsKey provider >> not))
            ->
            { panel with
                state =
                    PanelPage.ModelPicker
                        { model with
                            customModel = None
                            effort = None
                            selected = None
                        }
            }
        | _ -> panel

    let clearSettingEdit panel =
        match panel.state with
        | PanelPage.ModelPicker model ->
            { panel with
                state = PanelPage.ModelPicker { model with customModel = None }
            }
        | _ -> panel

[<RequireQualifiedAccess>]
[<NoComparison>]
type PanelAction =
    | SetField of FormField * TextEditor
    | SetFieldText of FormField * string
    | ClearSelectedField
    | SetHubRow of HubRowId option
    | ToggleExpandedSession of string


module internal PanelInteraction =
    let update action (panel: ClientPanel) =
        match action with
        | PanelAction.SetHubRow(Some row) ->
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
                            expanded.Add id
                })
        | _ -> panel

/// A projection of the pending protocol request, not separately stored state.
type RecordRead =
    {
        source: RetainedEntry
        field: RecordField
        offset: int64
    }

type PendingCopy =
    {
        target: string
        source: RetainedEntry
        field: CopyContent
    }

[<RequireQualifiedAccess>]
type MessageOrigin =
    | Composer
    | Shell of displayId: string

    member this.shellDisplayId =
        match this with
        | MessageOrigin.Shell id -> Some id
        | MessageOrigin.Composer -> None

type QueuedMessage =
    {
        message: Message
        origin: MessageOrigin
    }

[<RequireQualifiedAccess>]
type RequestContext =
    | Message of MessageOrigin
    | PrepareRewind of editorVersion: int64 * text: string
    | RestorePrompt of InputDraft
    | RecordText of displayId: string
    | ConversationBody of displayId: string
    | ConversationCatchUp of ConversationPage list
    | GroupCandidates of append: bool
    | GroupProfile of draft: int
    | GroupAnswer of groupId: string
    | SetupBind
    | SettingsRead of panel: PanelKind
    | CapabilitySearch of followUp: string option
    | DetailSettingsSave of DetailSaveDestination
    | CredentialSettingsRead
    | VerifyChatGptProvider of name: string
    | SaveDefaultAfterBind of version: string * section: ConfigurationSection
    | ChatDefaultSave of DefaultSaveSection
    | Configuration
    | SessionMetadata of liveBaseline: (string * int64) option
    | Default

type PendingRequest =
    {
        target: string
        panelScope: PanelId option
        context: RequestContext
        /// Latest request for this operation and source; older receipts still retire independently.
        current: bool
        unconfirmed: bool
        request: Request
    }

    member this.operation =
        match this.context with
        | RequestContext.Configuration -> ClientOperation.Configuration
        | RequestContext.SessionMetadata _ -> ClientOperation.SessionMetadata
        | RequestContext.GroupAnswer _ -> ClientOperation.GroupAnswer
        | _ -> ClientOperation.ofRequest this.request

    member this.messageOrigin =
        match this.context with
        | RequestContext.Message origin -> origin
        | _ -> MessageOrigin.Composer

    member this.recordRead =
        match this.request, this.context with
        | Request.ReadHistory(_,
                              {
                                  view = HistoryReadView.RecordText(record, field, range)
                              }),
          (RequestContext.RecordText entry | RequestContext.ConversationBody entry) ->
            Some
                {
                    source = { record = record; entry = entry }
                    field = field
                    offset = range.offset
                }
        | _ -> None

type PendingAttachment =
    {
        id: string
        path: string
        label: string
    }

type AttachmentRead =
    {
        id: string
        target: string
        discard: bool
    }

[<NoComparison>]
type RecoveredDraft =
    {
        surface: ActiveSurface
        editor: TextEditor
        attachments: PendingAttachment list
        admission: AdmissionState
    }

[<RequireQualifiedAccess>]
[<NoComparison>]
type SubmittedPrompt =
    | Text of text: string * attachments: PendingAttachment list
    | Editor of editor: TextEditor * clearedVersion: int64 option * attachments: PendingAttachment list

    member this.attachments =
        match this with
        | SubmittedPrompt.Text(_, attachments)
        | SubmittedPrompt.Editor(_, _, attachments) -> attachments

[<RequireQualifiedAccess>]
[<NoComparison>]
type PromptDraft =
    | Submitted of surface: ActiveSurface * SubmittedPrompt
    | Recovered of RecoveredDraft

[<RequireQualifiedAccess>]
type DraftToolBaseline =
    | Pending
    | Inherited of string list
    | TooLarge

type CapabilityView =
    {
        query: string
        entries: CapabilityEntry list
        cursor: string option
        sessionId: string option
        baseline: DraftToolBaseline
        status: CapabilityStatus
        notice: string option
    }

type DraftSetup =
    {
        profile: string option
        profilePermissionMode: SessionPermissionMode option
        rawPrompt: bool option
        instructions: string option
        tools: string list option
        permissionMode: SessionPermissionMode option
    }

module DraftSetup =
    let empty =
        {
            profile = None
            profilePermissionMode = None
            rawPrompt = None
            instructions = None
            tools = None
            permissionMode = None
        }

type ConversationOptions =
    {
        provider: BindingChoice
        model: BindingChoice
        effort: BindingChoice
    }

type DraftConversation =
    {
        workdir: string
        setup: DraftSetup
        options: ConversationOptions
    }

[<RequireQualifiedAccess>]
type Conversation =
    | Draft of DraftConversation
    | Bound of session: string

type HistoryRepair = { after: int64; cursor: string option }

/// Focus and reading state are client values, independent of rendered controls.
type GitBranchCache =
    {
        directory: string
        session: string option
        branch: string option
    }

type GitBranchRequest =
    {
        id: string
        directory: string
        session: string option
    }

/// Record revisions determine freshness; first presentation determines live order.
[<NoComparison>]
type ConversationTimeline =
    private
        {
            items: Map<string, ClientItem>
            order: ImmutableList<string>
            unread: Set<string>
            previousEdit: (Map<string, ClientItem> * ClientItem list) option
        }

    member this.Items = this.items
    member this.Order = this.order
    member this.Unread = this.unread
    member internal this.PreviousEdit = this.previousEdit
    member this.Ordered = this.order |> Seq.map (fun id -> this.items[id]) |> List.ofSeq

    static member Empty =
        {
            items = Map.empty
            order = ImmutableList<string>.Empty
            unread = Set.empty
            previousEdit = None
        }

module ConversationTimeline =
    /// The header of a compaction summary's text, followed by the position it covers.
    let private key (item: ClientItem) =
        item.recordPosition.IsNone, item.recordPosition, (if item.kind = ItemKind.Reasoning then 0 else 1), item.id

    let private indexBody (known: Set<string>) (item: ClientItem) =
        if
            ClientItem.hasConversationBody item
            && item.availability = Some ContentAvailability.Chunked
        then
            known.Add item.id
        else
            known.Remove item.id

    let private replace (item: ClientItem) timeline =
        { timeline with
            items = timeline.items.Add(item.id, item)
            unread = indexBody timeline.unread item
        }

    let private append (item: ClientItem) timeline =
        let order =
            if timeline.items.ContainsKey item.id then
                timeline.order
            else
                timeline.order.Add item.id

        { replace item timeline with
            order = order
        }

    let put (item: ClientItem) timeline =
        { append item timeline with
            previousEdit = Some(timeline.items, [ item ])
        }

    let appendLive items timeline =
        { List.fold (fun timeline item -> append item timeline) timeline items with
            previousEdit = Some(timeline.items, items)
        }

    let map change timeline =
        ({ timeline with previousEdit = None }, timeline.items)
        ||> Map.fold (fun current _ item ->
            let result = change item

            if obj.ReferenceEquals(result, item) then
                current
            else
                replace { result with id = item.id } current)

    let remove ids timeline =
        {
            items = timeline.items |> Map.filter (fun id _ -> not (Set.contains id ids))
            order = timeline.order.RemoveAll(fun id -> Set.contains id ids)
            unread = Set.difference timeline.unread ids
            previousEdit = None
        }

    /// Merge a whole page once; existing display slots never move.
    let mergeHistory (changes: ClientItem list) previous =
        let updated, added =
            ((previous, []), changes)
            ||> List.fold (fun (timeline, added) item ->
                let added =
                    if timeline.items.ContainsKey item.id then
                        added
                    else
                        item.id :: added

                replace item timeline, added)

        let mutable incoming =
            added |> List.map (fun id -> key updated.items[id], id) |> List.sortBy fst

        let updated = { updated with previousEdit = None }

        if incoming.IsEmpty then
            updated
        else
            let order = previous.order.ToBuilder()
            use shown = (previous.order :> seq<string>).GetEnumerator()
            let mutable index = 0

            while not incoming.IsEmpty && shown.MoveNext() do
                let shownKey = key updated.items[shown.Current]

                while not incoming.IsEmpty && fst incoming.Head < shownKey do
                    order.Insert(index, snd incoming.Head)
                    incoming <- incoming.Tail
                    index <- index + 1

                index <- index + 1

            order.AddRange(incoming |> Seq.map snd)

            { updated with
                order = order.ToImmutable()
            }

    let rename oldId newId view =
        match view.items.TryFind oldId with
        | None -> view
        | Some item ->
            let renamed =
                view.items.TryFind newId |> Option.defaultValue { item with id = newId }

            {
                items = view.items.Remove(oldId).Add(newId, renamed)
                unread = indexBody (view.unread.Remove oldId) renamed
                previousEdit = None
                order =
                    view.order
                    |> Seq.map (fun id -> if id = oldId then newId else id)
                    |> Seq.distinct
                    |> ImmutableList.CreateRange
            }

[<NoComparison>]
type ConversationState =
    {
        binding: Conversation
        previousPermissionMode: SessionPermissionMode option
        gitBranchCache: GitBranchCache option
        gitBranchRequest: GitBranchRequest option
        timeline: ConversationTimeline
        cursor: string option
        historyLoaded: bool
        historyThrough: int64 option
        historyRepair: HistoryRepair option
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
        capabilities: CapabilityView option
    }

    member this.items = this.timeline.Items

    member this.session =
        match this.binding with
        | Conversation.Draft _ -> None
        | Conversation.Bound session -> Some session

    member this.setup =
        match this.binding with
        | Conversation.Draft draft -> draft.setup
        | Conversation.Bound _ -> DraftSetup.empty

    member private this.options =
        match this.binding with
        | Conversation.Draft draft -> draft.options
        | Conversation.Bound _ ->
            {
                provider = BindingChoice.Inherited None
                model = BindingChoice.Inherited None
                effort = BindingChoice.Inherited None
            }

    member this.providerChoice = this.options.provider
    member this.modelChoice = this.options.model
    member this.effortChoice = this.options.effort

    member this.Workdir(sessions: SessionIndex) =
        match this.binding with
        | Conversation.Draft draft -> draft.workdir
        | Conversation.Bound session ->
            sessions.detail session
            |> Option.bind (_.workspace >> WorkspaceSnapshot.directory)
            |> Option.defaultValue ""

    member this.Provider(sessions: SessionIndex) =
        match this.binding with
        | Conversation.Draft draft -> draft.options.provider.value
        | Conversation.Bound session -> sessions.detail session |> Option.bind _.binding.provider

    member this.Model(sessions: SessionIndex) =
        match this.binding with
        | Conversation.Draft draft -> draft.options.model.value
        | Conversation.Bound session -> sessions.detail session |> Option.map _.binding.model

    member this.Effort(sessions: SessionIndex) =
        match this.binding with
        | Conversation.Draft draft -> draft.options.effort.value
        | Conversation.Bound session -> sessions.detail session |> Option.bind _.binding.reasoning_effort

module ConversationState =
    let updateTimeline update (view: ConversationState) =
        { view with
            timeline = update view.timeline
        }

    let private editDraft change (view: ConversationState) =
        match view.binding with
        | Conversation.Draft draft ->
            { view with
                binding = Conversation.Draft(change draft)
            }
        | Conversation.Bound _ -> view

    let private options change =
        editDraft (fun draft ->
            { draft with
                options = change draft.options
            })

    let workdir value =
        editDraft (fun draft -> { draft with workdir = value })

    let providerChoice value =
        options (fun options -> { options with provider = value })

    let modelChoice value =
        options (fun options -> { options with model = value })

    let effortChoice value =
        options (fun options -> { options with effort = value })

    let setup value (view: ConversationState) =
        match view.binding with
        | Conversation.Draft draft ->
            { view with
                capabilities =
                    if draft.setup.profile = value.profile then
                        view.capabilities
                    else
                        None
                binding = Conversation.Draft { draft with setup = value }
            }
        | Conversation.Bound _ -> view

    let bind session (view: ConversationState) =
        if view.session = Some session then
            view
        else
            { view with
                binding = Conversation.Bound session
                capabilities = None
                gitBranchCache = None
                gitBranchRequest = None
            }

type ClientFocus =
    {
        key: string option
        region: FocusRegion
    }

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

[<NoComparison>]
type SearchReturn =
    {
        target: string
        bookmark: TranscriptBookmark
        expanded: Set<string>
    }

[<NoComparison>]
type FocusReturn =
    {
        surface: ClientFocus option
        omni: ClientFocus option
        shortcuts: ClientFocus option
        avatarOverlay: ClientFocus option
        search: SearchReturn option
    }

module FocusReturns =
    let empty =
        {
            surface = None
            omni = None
            shortcuts = None
            avatarOverlay = None
            search = None
        }

    let surface (returns: FocusReturn) = returns.surface
    let omni (returns: FocusReturn) = returns.omni
    let avatarOverlay (returns: FocusReturn) = returns.avatarOverlay
    let search (returns: FocusReturn) = returns.search
    let setSurface value (returns: FocusReturn) = { returns with surface = value }
    let setOmni value (returns: FocusReturn) = { returns with omni = value }
    let setAvatarOverlay value (returns: FocusReturn) = { returns with avatarOverlay = value }
    let setSearch value (returns: FocusReturn) = { returns with search = value }

[<NoComparison>]
type ClipboardPending =
    {
        operation: string
        target: string
        selection: (ReaderKey * TranscriptState) option
        frameText: string option
    }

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
    {
        operation: string
        target: string
        preferences: ClientPreferences
        origin: PreferenceSaveOrigin
        retryAvatar: bool
        queuedBackdropDim: (int * PanelId option) option
    }

    member this.backdropDim =
        this.queuedBackdropDim
        |> Option.map fst
        |> Option.defaultValue this.preferences.backdropDim

[<RequireQualifiedAccess>]
type SessionDestination =
    | Panel of PanelKind
    | Call of CallRef

[<RequireQualifiedAccess>]
type SpatialNavigation =
    | Back
    | EmptyBack
    | Forward
    | Previous
    | Next

[<RequireQualifiedAccess>]
[<NoComparison>]
type ClientAction =
    | SearchSessions of cursor: string option
    | OpenBrowserSession of string
    | SearchHistory of cursor: string option
    | SetQuestionDraft of EditorKey * TextEditor
    | AppendQuestionAnswer of session: string * question: string * text: string
    | SubmitQuestionAnswer of session: string * question: string
    | OpenLink of string
    | OpenConversationLink of session: string * target: string
    | OpenModelSettings
    | OpenThemePicker of string option
    | FocusPanelFilter of FormField
    | FocusPanelList of PanelList
    | OpenSetup
    | RefreshAvailableModels
    | ReloadSettings
    | OpenSettingChoice of FormField
    | SubmitBackdropDim
    | OpenAvatarSettings of AvatarSettingField
    | ModelPicker of ModelPickerAction
    | Detail of DetailAction
    | Group of GroupAction
    | OpenGroupSession of string
    | ReturnToGroupOrParent
    | Navigate of SpatialNavigation
    | ToggleGroupOrder
    | ToggleGroupNote
    | PostGroupNote
    | RetryGroupHistory of string
    | GroupContinue
    | GroupQuestion of int
    | OpenGroupQuestion of session: string
    | SelectGroupAnswer of session: string * question: string * optionId: string
    | BrowseTools
    | BrowseSetting of FormField
    | SearchCapabilities
    | ToggleTool of string
    | StartEmptyDraftTools
    | StepSetting of FormField * int
    | PanelMessage of scope: PanelId * PanelMsg
    | PanelGesture of scope: PanelId * actions: ClientAction list
    | AnswerQuestion of session: string * question: string * text: string
    | NewSession of string
    | SelectSession of string
    | VisitSession of session: string * destination: SessionDestination
    | OpenPanel of PanelKind
    | OpenHubGroups
    | OpenHubSessions
    | OpenAttention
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
    | ComposerEnter
    | ComposerTab
    | ComposerDismiss
    | ComposerBackspace
    | OpenExternalEditor
    | OpenPanelExternalEditor of FormField
    | PasteImage
    | RemoveAttachment of id: string
    | ComposerDelete
    | ComposerVertical of delta: int * textColumns: int
    | CopyComposerSelection
    | RetryFrameCopy
    | PasteComposerText of string
    | SetExiting of bool
    | Reader of key: ReaderKey * action: ReaderAction
    | OpenOmniPalette
    | ToggleOmniPalette
    | ToggleTodo of session: string
    | SetOmniEditor of TextEditor
    | MoveOmni of delta: int * visibleRows: int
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
    | UpdatePanel of PanelAction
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
    | SwitchModel of string
    | SetBinding of workdir: string option * model: string option * effort: string option
    | SetShellMode of bool
    | SetShellSharing of bool
    | StopAgent
    | CompactContext of focus: string option
    | AskSideQuestion of string
    | CyclePermissionMode
    | TogglePlanMode
    /// Replaces the `@query` being typed with `@path `.
    | OpenShortcuts
    | CloseComposerTray
    | SelectReference of queryId: string * path: string
    | CompleteReference of queryId: string * path: string
    | CopyLatest
    | CopySelection of readerKey: ReaderKey
    | CopyItem of displayId: string * content: CopyContent
    | Copy of string
    | Notice of string
    | Progress of string
    | DismissNotice
    | Reconnect
    | AvatarNotice of string
    | Avatar of AvatarAction
    | EditStagePreferences of StagePreferenceEdit
    | PanAvatar of columns: int * rows: int * dx: int * dy: int
    | Quit
    /// Leave the background host; with `stop`, first stop the work of every running Session.
    | QuitAgent

[<NoComparison>]
type OmniPaletteState =
    {
        editor: TextEditor
        selectedAction: ClientAction option
        top: int
    }

module internal OmniPaletteState =
    let create () =
        {
            editor = TextEditor()
            selectedAction = None
            top = 0
        }

[<NoComparison>]
type PromptSearchState =
    {
        original: TextEditor
        key: EditorKey
        selected: string option
    }

type ReferenceState =
    {
        target: string
        panelScope: PanelId option
        focusReturn: ClientFocus option
        start: int
        workdir: string
        queryId: string
        query: string
        paths: string list option
        searching: bool
        selected: string option
    }

[<RequireQualifiedAccess>]
[<NoComparison>]
type ComposerTray =
    | None
    | Slash of index: int
    | HistorySearch of PromptSearchState
    | Reference of ReferenceState
    | Shortcuts

[<NoComparison>]
type TerminalInteractionState =
    {
        backtrackPrimed: bool
        clipboardPending: ClipboardPending option
        frameCopyRetry: (string * string) option
        attachmentRead: AttachmentRead option
        terminal: UiInteractionState
        editors: Map<EditorKey, TextEditor>
        exiting: bool
        avatar: AvatarInteraction option
        omniPalette: OmniPaletteState option
        composerTray: ComposerTray
        todoExpanded: bool
        slashDismissed: string option
        readers: Map<ReaderKey, TranscriptState>
        historyPositions: Map<EditorKey, string array * int>
        focusReturns: FocusReturn
        focusIntent: FocusIntent
    }

    member this.historySearch =
        match this.composerTray with
        | ComposerTray.HistorySearch search -> Some search
        | _ -> None

    member this.reference =
        match this.composerTray with
        | ComposerTray.Reference reference -> Some reference
        | _ -> None

    member this.shortcutsOpen = this.composerTray = ComposerTray.Shortcuts

    /// The stored reader, or an empty reader that has not been presented.
    member this.reader key =
        this.readers.TryFind key |> Option.defaultWith (fun () -> TranscriptState())

    /// The stored editor, or one shared empty editor whose revision stays stable.
    member this.editor key =
        this.editors.TryFind key |> Option.defaultValue EmptyEditor.value

module TerminalInteractionState =
    let empty =
        {
            backtrackPrimed = false
            clipboardPending = None
            frameCopyRetry = None
            attachmentRead = None
            terminal = UiInteractionState.Empty
            editors = Map.empty
            exiting = false
            avatar = None
            omniPalette = None
            composerTray = ComposerTray.None
            todoExpanded = false
            slashDismissed = None
            readers = Map.empty
            historyPositions = Map.empty
            focusReturns = FocusReturns.empty
            focusIntent = FocusIntent.Unchanged
        }

type TurnTiming =
    {
        startedMs: int64
        stepStartedMs: int64
    }

type DirectorTurn =
    {
        startedMs: int64
        tools: Set<string>
        failed: bool
        answered: bool
        boundaryKnown: bool
    }

type DirectorCompaction =
    {
        requestId: string
        afterPosition: int64 option
    }

[<RequireQualifiedAccess>]
type DirectorConnection =
    | Initial
    | Observing of staleCalls: Set<string>
    | AwaitingRefresh of previous: SessionDetail option * staleCalls: Set<string>

/// Activity derived once from an immutable conversation item map.
[<NoComparison>]
type DirectorItems =
    {
        entries: Map<string, ClientItem>
        active: ClientItem list
        position: int64 option
        edited: (Map<string, ClientItem> * ClientItem list) option
    }

module DirectorItems =
    let empty =
        {
            entries = Map.empty
            active = []
            position = None
            edited = None
        }

    let private isActive (item: ClientItem) =
        item.state = ItemState.Running || item.state = ItemState.Streaming

    let observe
        (entries: Map<string, ClientItem>)
        (edited: (Map<string, ClientItem> * ClientItem list) option)
        previous
        =
        if obj.ReferenceEquals(entries, previous.entries) then
            previous
        else
            match edited with
            | Some(before, changed) when obj.ReferenceEquals(before, previous.entries) ->
                let changedIds = changed |> List.map _.id |> Set.ofList

                {
                    entries = entries
                    active =
                        (previous.active |> List.filter (fun item -> not (changedIds.Contains item.id)))
                        @ List.filter isActive changed
                    position =
                        List.fold
                            (fun position (item: ClientItem) -> max position item.recordPosition)
                            previous.position
                            changed
                    edited = edited
                }
            | _ ->
                let active, position =
                    (([], None), entries)
                    ||> Map.fold (fun (active, position) _ item ->
                        let active = if isActive item then item :: active else active

                        active, max position item.recordPosition)

                {
                    entries = entries
                    active = active
                    position = position
                    edited = None
                }


[<NoComparison>]
type DirectorSignals =
    {
        session: string option
        connection: DirectorConnection
        items: DirectorItems
        turn: DirectorTurn option
        compaction: DirectorCompaction option
        hasError: bool
        streamingChunks: int
        completedTurns: int
        completedCompactions: int
        lastTurnDurationSeconds: float
        lastTurnToolCount: int
        lastModelActivityMs: int64 option
    }

module DirectorSignals =
    let empty =
        {
            session = None
            connection = DirectorConnection.Initial
            items = DirectorItems.empty
            turn = None
            compaction = None
            hasError = false
            streamingChunks = 0
            completedTurns = 0
            completedCompactions = 0
            lastTurnDurationSeconds = 0.
            lastTurnToolCount = 0
            lastModelActivityMs = None
        }

[<NoComparison>]
type RecordTextProgress =
    {
        nextOffset: int64
        totalBytes: int64
        text: ClientText
    }

[<RequireQualifiedAccess>]
type ConnectionState =
    | Connected
    | Disconnected
    | Reconnecting

[<RequireQualifiedAccess; NoComparison>]
type PanelStack =
    private
    | Empty
    | Covered of (ClientPanel * ClientFocus) * (ClientPanel * ClientFocus) list
    | Visible of ClientPanel * (ClientPanel * ClientFocus) list

    member this.panel =
        match this with
        | PanelStack.Visible(panel, _) -> Some panel
        | _ -> None

    member this.covered =
        match this with
        | PanelStack.Visible(_, covered) -> covered
        | PanelStack.Covered(head, tail) -> head :: tail
        | PanelStack.Empty -> []

module PanelStack =
    let empty = PanelStack.Empty

    let create panel covered =
        match panel, covered with
        | Some panel, _ -> PanelStack.Visible(panel, covered)
        | None, [] -> PanelStack.Empty
        | None, head :: tail -> PanelStack.Covered(head, tail)

    let show (panel, covered) = create (Some panel) covered

[<NoComparison>]
type ClientSnapshot =
    {
        active: ActiveSurface
        windowFocused: bool
        nowMs: int64
        turnTimings: Map<string, TurnTiming>
        director: DirectorSignals
        lastSession: string
        groupReturn: GroupReturn option
        groupDirectory: Map<string, GroupDirectoryEntry>
        groupRead: GroupListRead option
        groupListQuery: string option
        groupListError: string option
        subscribedGroup: string option
        groupOpenVersion: int64
        requestPrefix: string
        requestSequence: int64
        panelSequence: int64
        footerPathPicker: PanelId option
        customThemes: Map<string, VsCodeTheme.CustomTheme>
        themeDiagnostics: string list
        themePicker: PanelId option
        workdir: string
        conversations: Map<string, ConversationState>
        /// Conversation owners enqueue presentation work; the complete transition drains it.
        presentationUpdates: Set<string>
        host: HostSnapshot option
        sessions: SessionIndex
        /// Messages and tasks read for each Session ID; display items derive from them.
        records: Map<string, SessionRecords>
        pending: Map<string, PendingRequest>
        messageOrder: string list
        drafts: Map<string, PromptDraft>
        metadataRefresh: string list
        compactingSessions: Set<string>
        recordProgress: Map<string * RetainedEntry * RecordField, RecordTextProgress>
        pendingCopy: PendingCopy option
        availableModels: Map<string option, AvailableModelEntry>
        conversationDefaults: SettingsSnapshot option
        settingsPanelRead: string option
        companionPacks: CompanionPack list
        terminalGraphics: AvatarDisplay option
        preferences: ClientPreferences
        preferencesPending: PreferencesPending option
        setup: SetupWizard.Model option
        setupModels: AvailableModel list option
        setupAutoOpen: bool
        setupCompletedAt: int64 option
        starterDismissed: bool
        panelStack: PanelStack
        interaction: TerminalInteractionState
        connection: ConnectionState
        feedback: ClientFeedback
    }

    member this.connected = this.connection = ConnectionState.Connected
    member this.reconnecting = this.connection = ConnectionState.Reconnecting

    member this.setupData: SetupWizard.Data =
        {
            settings = this.conversationDefaults
            preferences = this.preferences
            packs = this.companionPacks
            models = this.setupModels
        }

    member this.stageDisplay =
        let preferred =
            this.interaction.avatar
            |> Option.bind _.graphicsShortcut
            |> Option.orElse this.terminalGraphics

        AvatarInteraction.display preferred this.preferences.avatar this.preferences.companion

    member this.panel = this.panelStack.panel
    member this.coveredPanels = this.panelStack.covered

    member this.attention =
        this.sessions.details
        |> Seq.filter (fun detail -> detail.question.IsSome || detail.state = SessionRunState.Waiting)
        |> Seq.map _.session
        |> Set.ofSeq

    member this.hostInstance =
        this.host
        |> Option.map _.instance
        |> Option.orElseWith (fun () ->
            this.sessions.details
            |> Seq.tryFind (fun detail -> this.sessions.confirmed detail.session)
            |> Option.map _.instance)

    member private this.boundSessions = this.conversations.Values |> Seq.choose _.session

    member private this.panels =
        Seq.append (Option.toList this.panel) (Seq.map fst this.coveredPanels)

    member private this.sessionPages =
        [
            for panel in this.panels do
                match panel.state with
                | PanelPage.Status { snapshot = Some status } -> yield box status.sessions
                | PanelPage.Hub { page = Some(_, page) } -> yield box page.ids
                | _ -> ()
        ]

    member this.retainSessions(previous: ClientSnapshot) =
        let samePages =
            obj.ReferenceEquals(this.panelStack, previous.panelStack)
            || (let current = this.sessionPages
                let prior = previous.sessionPages

                current.Length = prior.Length
                && List.forall2 (fun a b -> obj.ReferenceEquals(a, b)) current prior)

        let sameBindings =
            obj.ReferenceEquals(this.conversations, previous.conversations)
            || Set.ofSeq this.boundSessions = Set.ofSeq previous.boundSessions

        if
            samePages
            && sameBindings
            && obj.ReferenceEquals(this.sessions.detailedIds, previous.sessions.detailedIds)
        then
            this
        else
            let withParent id =
                seq {
                    yield id
                    yield! Option.toList (this.sessions.entry id).parent
                }

            let references =
                seq {
                    for id in this.boundSessions do
                        yield! withParent id

                    for panel in this.panels do
                        match panel.state with
                        | PanelPage.Status { snapshot = Some status } ->
                            for row in status.sessions do
                                yield row.session
                                yield! Option.toList row.parent
                        | PanelPage.Hub { page = Some(_, page) } ->
                            for id in page.ids do
                                yield! withParent id
                        | _ -> ()
                }

            let retained =
                references
                |> Seq.fold (fun (entries: Map<_, _>) id -> entries.Add(id, this.sessions.entry id)) Map.empty

            { this with
                sessions =
                    {
                        entries = retained
                        detailedIds = this.sessions.detailedIds |> Set.filter retained.ContainsKey
                    }
            }

    member this.groupQuestion =
        this.panel
        |> Option.bind (fun panel ->
            match panel.state with
            | PanelPage.Question(QuestionModel.Group selected) -> selected
            | _ -> None)

    member this.selected =
        match this.active with
        | ActiveSurface.Session key -> key
        | ActiveSurface.Group _ -> this.lastSession

    member this.groupView id =
        this.groupDirectory.TryFind id |> Option.bind _.view

    member this.groupSummaries =
        this.groupDirectory.Values |> Seq.choose _.summary |> List.ofSeq

    member this.activeGroup =
        match this.active with
        | ActiveSurface.Group cid -> this.groupView cid
        | ActiveSurface.Session _ -> None

    member this.readerKey =
        match this.active with
        | ActiveSurface.Session key -> ReaderKey.Conversation key
        | ActiveSurface.Group cid -> ReaderKey.Group cid

    member this.recoveredDrafts =
        this.drafts
        |> Map.toList
        |> List.choose (function
            | id, PromptDraft.Recovered draft -> Some(id, draft)
            | _ -> None)

    member this.notice = this.feedback.notice

    member this.focusOrigin =
        {
            key =
                if this.interaction.terminal.FocusedKey = "" then
                    None
                else
                    Some this.interaction.terminal.FocusedKey
            region = FocusRegion.ofKey this.interaction.terminal.FocusedRegion
        }

[<RequireQualifiedAccess>]
[<NoEquality; NoComparison>]
type ClientEvent =
    | Act of ClientAction
    | Setup of SetupWizard.Msg
    | LoadConfiguration
    | LoadInitialSession
    | InvalidReply of id: string * reason: string
    | Received of ServerFrame
    | TerminalFocusChanged of bool
    | ReadersPrepared of Map<ReaderKey, TranscriptState> * (string -> Rect option)
    | StageFeedbackChanged of ClientFeedback
    | SubscriptionRegistered of Request
    | Tick
    | ConfirmationExpired of int64
    | Disconnected of string
    | Reconnected
    | ReconnectFailed of string
    /// Local paths found for a reference query, relative to the conversation's working directory.
    | PathsFound of id: string * paths: string list
    | PathPickerRead of id: string * Result<PathPickerReadResult, string>
    | FrameCopyRequested of text: string
    | ClipboardFinished of operation: string * target: string * result: Result<ClipboardDelivery, string>
    | ExternalEditFinished of ExternalEditTarget * baseVersion: int64 * Result<string, string>
    | AttachmentRead of id: string * Result<PendingAttachment option, string>
    | ShellOutput of target: string * id: string * text: string
    | ShellFinished of target: string * id: string * share: bool * result: ShellResult
    | GitBranchRead of target: string * id: string * directory: string * branch: string option
    | ThemesDiscovered of VsCodeTheme.CustomTheme list * string list
    | CompanionPacksDiscovered of CompanionPack list
    | TerminalGraphicsChanged of AvatarDisplay option
    | PreferencesLoaded of Result<ClientPreferences, string>
    | PreferencesSaved of operation: string * result: Result<ClientPreferences, string>

[<RequireQualifiedAccess>]
[<NoComparison>]
type ClientEffect =
    /// Lists local paths under a directory whose relative path contains the query.
    | SearchPaths of id: string * directory: string * query: string * delayMs: int
    | ReadPathPicker of id: string * PathPickerRead
    | Setup of SetupWizard.Effect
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
    | ReloadThemes
    | ReloadCompanionPacks
    | Quit
    | QuitAgent of closeWindow: bool
