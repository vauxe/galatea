namespace Galatea.Tui

open System
open System.IO
open System.Text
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

[<RequireQualifiedAccess>]
type ClientText =
    | Complete of string
    | Segmented of newestFirst: string list * length: int * materialized: Lazy<string>

module ClientText =
    let private flatten (newestFirst: string list) (length: int) =
        let result = StringBuilder(length)

        for text in List.rev newestFirst do
            result.Append(text) |> ignore

        result.ToString()

    let ofString (text: string) = ClientText.Complete text

    let length content =
        match content with
        | ClientText.Complete text -> text.Length
        | ClientText.Segmented(_, length, _) -> length

    let append (text: string) content =
        if String.IsNullOrEmpty text then
            content
        else
            let newestFirst, length =
                match content with
                | ClientText.Complete previous when previous.Length = 0 -> [ text ], text.Length
                | ClientText.Complete previous -> [ text; previous ], previous.Length + text.Length
                | ClientText.Segmented(newestFirst, length, _) -> text :: newestFirst, length + text.Length

            ClientText.Segmented(newestFirst, length, lazy (flatten newestFirst length))

    let materialize content =
        match content with
        | ClientText.Complete text -> text
        | ClientText.Segmented(_, _, materialized) -> materialized.Value

    /// Prove an append from shared segment ancestry without reading either
    /// revision's materialized string. An unrelated replacement is not proof,
    /// even if its contents happen to have the same prefix.
    let tryAppended previous current =
        if obj.ReferenceEquals(previous, current) then
            Some ""
        else
            match previous, current with
            | ClientText.Complete before, ClientText.Complete after when obj.ReferenceEquals(before, after) -> Some ""
            | _, ClientText.Segmented(chunks, total, _) when total >= length previous ->
                let rec takeAdded (remaining: string list) added suffix =
                    match remaining with
                    | chunk :: tail when added > 0 && chunk.Length <= added ->
                        takeAdded tail (added - chunk.Length) (chunk :: suffix)
                    | _ -> remaining, added, suffix

                let remaining, added, suffix = takeAdded chunks (total - length previous) []

                let shared =
                    match previous, remaining with
                    | ClientText.Segmented(before, _, _), _ -> obj.ReferenceEquals(before, remaining)
                    | ClientText.Complete "", [] -> true
                    | ClientText.Complete before, [ retained ] -> obj.ReferenceEquals(before, retained)
                    | _ -> false

                if added = 0 && shared then
                    Some(String.concat "" suffix)
                else
                    None
            | _ -> None

/// Merge authority: delivery ordering and retained record positions are separate domains.
[<RequireQualifiedAccess>]
type ClientItemSource =
    | Local
    | Reply of Map<string, int64 * string>
    | Record of int64

/// A displayed entry and the retained record that supplies its content.
type RetainedEntry = { record: RecordId; entry: string }

type ClientItem =
    { id: string
      kind: ItemKind
      label: string
      tool: string option
      textContent: ClientText
      source: ClientItemSource
      state: ItemState
      call: string option
      turn: string option

      record: RecordId option
      arguments: string option
      summary: ToolSummary option
      parts: HistoryPart list
      availability: ContentAvailability option
      partCount: int64 option
      fullText: Map<RecordField, string>
      contentSlices: Map<int, ContentSlice>
      metadata: ItemMetadata option }

    member this.text = ClientText.materialize this.textContent

    member this.retained =
        this.record |> Option.map (fun record -> { record = record; entry = this.id })

    member this.recordPosition =
        match this.source with
        | ClientItemSource.Record position -> Some position
        | _ -> None

module ClientItem =
    let isShell (item: ClientItem) =
        item.kind = ItemKind.Shell
        || (item.kind = ItemKind.Context
            && item.metadata |> Option.bind _.shell |> Option.isSome)

    /// Output coordinates count UTF-16 characters in the complete sourced message.
    let outputText (item: ClientItem) (text: string) =
        if item.kind = ItemKind.Shell then
            Ok text
        else
            match item.metadata |> Option.bind _.shell with
            | Some { output_offset = Some offset
                     output_length = Some length } when
                offset >= 0
                && length >= 0
                && offset <= text.Length
                && length <= text.Length - offset
                ->
                Ok(text.Substring(offset, length))
            | _ -> Error "The complete command output is unavailable."

    let displayText unavailable (item: ClientItem) =
        let text = item.fullText.TryFind RecordField.Text |> Option.defaultValue item.text

        if isShell item then
            outputText item text |> Result.defaultValue unavailable
        else
            text

[<RequireQualifiedAccess>]
type ClientPanelData =
    | Question of QuestionSnapshot
    | History of HistoryPage
    | Settings of SettingsSnapshot
    | Workspace of WorkspaceReply
    | Sessions of SessionPage

module ClientPanelData =
    let sessions =
        function
        | ClientPanelData.Sessions data -> Some data
        | _ -> None

    let settings =
        function
        | ClientPanelData.Settings value -> Some value
        | _ -> None

    let workspace =
        function
        | ClientPanelData.Workspace reply -> Some reply
        | _ -> None

    let workspaceText data =
        workspace data |> Option.bind WorkspaceReply.text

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

type Conversation =
    { session: string option
      workdir: string
      gitBranchCache: (string * string option * string option) option
      gitBranchRequest: (string * string * string option) option
      modelChoice: BindingChoice
      effortChoice: BindingChoice
      items: Map<string, ClientItem>
      includedInputs: Set<string>
      displayOrder: string list
      toolDetails: Map<string, ClientItem list>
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
      references: CapturedContent list }

    member this.model = this.modelChoice.value
    member this.effort = this.effortChoice.value

/// Record revisions determine freshness; first presentation determines live order.
module ConversationItems =
    /// The header of a compaction summary's text, followed by the position it covers.
    let compactionSummaryPrefix = "Conversation summary through position "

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
    let ordered (view: Conversation) =
        let existing = view.displayOrder |> List.choose view.items.TryFind

        if existing.Length = view.items.Count then
            existing
        else
            let known = Set.ofList view.displayOrder

            let incoming =
                view.items
                |> Map.toList
                |> List.choose (fun (id, item) -> if known.Contains id then None else Some item)
                |> List.sortBy key

            merge existing incoming

    let private settle included (item: ClientItem) =
        if
            item.kind = ItemKind.User
            && item.state = ItemState.Pending
            && Set.contains item.id included
        then
            { item with state = ItemState.Included }
        else
            item

    let private applyIncluded included (items: Map<string, ClientItem>) =
        items |> Map.map (fun _ -> settle included)

    /// Changing one item settles only that item, so a streaming delta costs a constant number of map operations.
    let put (item: ClientItem) (view: Conversation) =
        let order =
            if view.items.ContainsKey item.id then
                view.displayOrder
            else
                (ordered view |> List.map _.id) @ [ item.id ]

        let item = settle view.includedInputs item
        let items = view.items.Add(item.id, item)

        { view with
            items = items
            displayOrder = order }

    let remove ids (view: Conversation) =
        { view with
            items = view.items |> Map.filter (fun id _ -> not (Set.contains id ids))
            displayOrder = view.displayOrder |> List.filter (fun id -> not (Set.contains id ids)) }

    /// Merge a whole page once; existing display slots never move.
    let mergeHistory items (view: Conversation) =
        let updated =
            { view with
                items = applyIncluded view.includedInputs items }

        { updated with
            displayOrder = ordered updated |> List.map _.id }

    let rename oldId newId (view: Conversation) =
        match view.items.TryFind oldId with
        | None -> view
        | Some item ->
            { view with
                items =
                    view.items
                        .Remove(oldId)
                        .Add(
                            newId,
                            view.items.TryFind newId
                            |> Option.defaultValue (settle view.includedInputs { item with id = newId })
                        )
                displayOrder =
                    view.displayOrder
                    |> List.map (fun id -> if id = oldId then newId else id)
                    |> List.distinct }

type DirectoryTree =
    { root: string
      pages: Map<string, DirectoryPage>
      expanded: Set<string> }

module DirectoryTree =
    let empty =
        { root = ""
          pages = Map.empty
          expanded = Set.empty }

[<RequireQualifiedAccess>]
type DirectoryAction =
    | Expand of string
    | Collapse of string
    | Clear
    | SetRoot of string

/// Interaction values belong to a navigation page, including when another page covers it.
type PanelViewState =
    { listSelections: Map<PanelListKey, string>
      expandedSessions: Set<string>
      focusedSessionId: string option
      attentionOnly: bool
      stateFilter: SessionRunState option
      fileSearch: string
      fileSearchDirectory: string
      showIgnored: bool
      workspaceOptions: bool
      staged: bool }

    static member Empty =
        { listSelections = Map.empty
          expandedSessions = Set.empty
          focusedSessionId = None
          attentionOnly = false
          stateFilter = None
          fileSearch = ""
          fileSearchDirectory = "."
          showIgnored = false
          workspaceOptions = false
          staged = false }

/// Workspace browser data cannot contain settings or conversation-history replies.
type WorkspacePanelState =
    { data: WorkspaceReply option
      tree: DirectoryTree
      searchSource: (string * string) option }

    static member Empty =
        { data = None
          tree = DirectoryTree.empty
          searchSource = None }

[<RequireQualifiedAccess>]
type ReaderSource =
    | File
    | Diff
    | Capture

    member this.key =
        match this with
        | ReaderSource.File -> "files"
        | ReaderSource.Diff -> "changes"
        | ReaderSource.Capture -> "reference"

type ReaderPanelState =
    { source: ReaderSource
      path: string
      data: WorkspaceReply option }

    static member Empty =
        { source = ReaderSource.File
          path = ""
          data = None }

[<RequireQualifiedAccess>]
type PanelState =
    | Settings of SettingsSnapshot option
    | Model of SettingsSnapshot option
    | Setup of SettingsSnapshot option
    | Files of WorkspacePanelState
    | Changes of WorkspacePanelState
    | Reference of WorkspacePanelState
    | Search of HistoryPage option
    | Rewind of HistoryPage option
    | Question of QuestionSnapshot option
    | Reader of ReaderPanelState
    | References
    | Sessions of SessionPage option
    | Status
    | Budget
    | Tools
    | Call
    | Item
    | Diagnostics
    | Help
    | Notice
    | Rename
    | Close

    member this.kind =
        match this with
        | PanelState.Settings _ -> PanelKind.Settings
        | PanelState.Model _ -> PanelKind.Model
        | PanelState.Setup _ -> PanelKind.Setup
        | PanelState.Files _ -> PanelKind.Files
        | PanelState.Changes _ -> PanelKind.Changes
        | PanelState.Reference _ -> PanelKind.Reference
        | PanelState.Search _ -> PanelKind.Search
        | PanelState.Rewind _ -> PanelKind.Rewind
        | PanelState.Question _ -> PanelKind.Question
        | PanelState.Reader _ -> PanelKind.Reader
        | PanelState.References -> PanelKind.References
        | PanelState.Sessions _ -> PanelKind.Sessions
        | PanelState.Status -> PanelKind.Status
        | PanelState.Budget -> PanelKind.Budget
        | PanelState.Tools -> PanelKind.Tools
        | PanelState.Call -> PanelKind.Call
        | PanelState.Item -> PanelKind.Item
        | PanelState.Diagnostics -> PanelKind.Diagnostics
        | PanelState.Help -> PanelKind.Help
        | PanelState.Notice -> PanelKind.Notice
        | PanelState.Rename -> PanelKind.Rename
        | PanelState.Close -> PanelKind.Close

module PanelState =
    let create =
        function
        | PanelKind.Settings -> PanelState.Settings None
        | PanelKind.Model -> PanelState.Model None
        | PanelKind.Setup -> PanelState.Setup None
        | PanelKind.Files -> PanelState.Files WorkspacePanelState.Empty
        | PanelKind.Changes -> PanelState.Changes WorkspacePanelState.Empty
        | PanelKind.Reference -> PanelState.Reference WorkspacePanelState.Empty
        | PanelKind.Search -> PanelState.Search None
        | PanelKind.Rewind -> PanelState.Rewind None
        | PanelKind.Question -> PanelState.Question None
        | PanelKind.Reader -> PanelState.Reader ReaderPanelState.Empty
        | PanelKind.References -> PanelState.References
        | PanelKind.Sessions -> PanelState.Sessions None
        | PanelKind.Status -> PanelState.Status
        | PanelKind.Budget -> PanelState.Budget
        | PanelKind.Tools -> PanelState.Tools
        | PanelKind.Call -> PanelState.Call
        | PanelKind.Item -> PanelState.Item
        | PanelKind.Diagnostics -> PanelState.Diagnostics
        | PanelKind.Help -> PanelState.Help
        | PanelKind.Notice -> PanelState.Notice
        | PanelKind.Rename -> PanelState.Rename
        | PanelKind.Close -> PanelState.Close

    let data =
        function
        | PanelState.Settings value
        | PanelState.Model value
        | PanelState.Setup value -> value |> Option.map ClientPanelData.Settings
        | PanelState.Files value
        | PanelState.Changes value
        | PanelState.Reference value -> value.data |> Option.map ClientPanelData.Workspace
        | PanelState.Search value
        | PanelState.Rewind value -> value |> Option.map ClientPanelData.History
        | PanelState.Question value -> value |> Option.map ClientPanelData.Question
        | PanelState.Sessions value -> value |> Option.map ClientPanelData.Sessions
        | PanelState.Reader value -> value.data |> Option.map ClientPanelData.Workspace
        | _ -> None

    /// Replies reach a panel through its request identity, so data of another
    /// kind is a routing bug rather than a reply to discard.
    let withData value state =
        match state, value with
        | (PanelState.Settings _ | PanelState.Model _ | PanelState.Setup _), (None | Some(ClientPanelData.Settings _)) ->
            let settings = value |> Option.bind ClientPanelData.settings

            match state with
            | PanelState.Model _ -> PanelState.Model settings
            | PanelState.Setup _ -> PanelState.Setup settings
            | _ -> PanelState.Settings settings
        | (PanelState.Files current | PanelState.Changes current | PanelState.Reference current),
          (None | Some(ClientPanelData.Workspace _)) ->
            let current =
                { current with
                    data = value |> Option.bind ClientPanelData.workspace }

            match state with
            | PanelState.Changes _ -> PanelState.Changes current
            | PanelState.Reference _ -> PanelState.Reference current
            | _ -> PanelState.Files current
        | PanelState.Reader current, (None | Some(ClientPanelData.Workspace _)) ->
            PanelState.Reader
                { current with
                    data = value |> Option.bind ClientPanelData.workspace }
        | PanelState.Search _, None -> PanelState.Search None
        | PanelState.Search _, Some(ClientPanelData.History page) -> PanelState.Search(Some page)
        | PanelState.Rewind _, None -> PanelState.Rewind None
        | PanelState.Rewind _, Some(ClientPanelData.History page) -> PanelState.Rewind(Some page)
        | PanelState.Question _, None -> PanelState.Question None
        | PanelState.Question _, Some(ClientPanelData.Question question) -> PanelState.Question(Some question)
        | PanelState.Sessions _, None -> PanelState.Sessions None
        | PanelState.Sessions _, Some(ClientPanelData.Sessions page) -> PanelState.Sessions(Some page)
        | _, None -> state
        | _, Some _ -> invalidOp ("The " + state.kind.key + " panel cannot hold reply data of another kind.")

    let reader =
        function
        | PanelState.Reader value -> Some value
        | _ -> None

    let workspace =
        function
        | PanelState.Files value
        | PanelState.Changes value
        | PanelState.Reference value -> Some value
        | _ -> None

    let mapWorkspace change =
        function
        | PanelState.Files value -> PanelState.Files(change value)
        | PanelState.Changes value -> PanelState.Changes(change value)
        | PanelState.Reference value -> PanelState.Reference(change value)
        | state -> state

/// Navigation metadata is shared; each panel variant owns its accepted data.
type ClientPanel =
    { saveOnClose: bool
      view: PanelViewState
      viewIdentity: int64
      owner: string
      state: PanelState
      request: string option
      notice: string option }

    member this.name = this.state.kind
    member this.data = PanelState.data this.state
    member this.reader = PanelState.reader this.state

    member this.tree =
        this.state
        |> PanelState.workspace
        |> Option.map _.tree
        |> Option.defaultValue DirectoryTree.empty

    member this.searchSource =
        this.state |> PanelState.workspace |> Option.bind _.searchSource

    member this.viewPrefix = "page:" + string<int64> this.viewIdentity + ":"
    member this.listViewKey(slot: PanelListSlot) = this.viewPrefix + slot.key

    member this.sessionPage =
        match this.state with
        | PanelState.Sessions page -> page
        | _ -> None

    member this.sessionRows =
        this.sessionPage
        |> Option.map (fun page ->
            page.entries
            |> List.map (fun entry -> entry.snapshot.session, entry)
            |> Map.ofList)
        |> Option.defaultValue Map.empty

    member this.gitStatus =
        this.state
        |> PanelState.workspace
        |> Option.bind _.data
        |> Option.bind (function
            | WorkspaceReply.GitStatus page -> Some page
            | _ -> None)

    member this.gitStatusEntries =
        this.gitStatus
        |> Option.map (fun page -> page.entries |> List.map (fun entry -> entry.path, entry) |> Map.ofList)
        |> Option.defaultValue Map.empty

module ClientPanel =
    let withData data (panel: ClientPanel) =
        { panel with
            state = PanelState.withData data panel.state }

    let withTree tree (panel: ClientPanel) =
        { panel with
            state = PanelState.mapWorkspace (fun value -> { value with tree = tree }) panel.state }

    let withSearchSource source (panel: ClientPanel) =
        { panel with
            state = PanelState.mapWorkspace (fun value -> { value with searchSource = source }) panel.state }

    let create owner name data =
        { saveOnClose = true
          view = PanelViewState.Empty
          viewIdentity = 0L
          owner = owner
          state = PanelState.create name |> PanelState.withData data
          request = None
          notice = None }

    /// The page owns both accumulated entries and their continuation cursor.
    let applyResponse request data (panel: ClientPanel) =
        match request, data with
        | Request.Sessions(_, query), ClientPanelData.Sessions page ->
            let previous =
                if query.cursor.IsSome then
                    panel.sessionPage |> Option.map _.entries |> Option.defaultValue []
                else
                    []

            let entries =
                previous @ page.entries
                |> List.rev
                |> List.distinctBy _.snapshot.session
                |> List.rev

            panel
            |> withData (Some(ClientPanelData.Sessions { page with entries = entries }))
        | Request.Workspace(_, { action = WorkspaceAction.List(_, cursor, _, _) }),
          ClientPanelData.Workspace(WorkspaceReply.List page) ->
            let previous =
                if cursor.IsSome then
                    panel.tree.pages.TryFind page.path
                    |> Option.map _.items
                    |> Option.defaultValue []
                else
                    []

            let page =
                { page with
                    items = previous @ page.items |> List.distinctBy _.path }

            panel
            |> withData None
            |> withSearchSource None
            |> withTree
                { panel.tree with
                    root = if panel.tree.root = "" then page.path else panel.tree.root
                    pages = panel.tree.pages.Add(page.path, page) }
        | Request.Workspace(_, { action = WorkspaceAction.GitStatus(_, cursor, _) }),
          ClientPanelData.Workspace(WorkspaceReply.GitStatus page) ->
            let previous =
                if cursor.IsSome then
                    panel.gitStatus |> Option.map _.entries |> Option.defaultValue []
                else
                    []

            panel
            |> withData (
                Some(
                    ClientPanelData.Workspace(
                        WorkspaceReply.GitStatus
                            { page with
                                entries = previous @ page.entries }
                    )
                )
            )
        | Request.Workspace(_, { action = WorkspaceAction.Search(path, query, _, _, _) }),
          ClientPanelData.Workspace(WorkspaceReply.Search _) ->
            panel |> withData (Some data) |> withSearchSource (Some(query, path))
        | _ -> panel |> withData (Some data)

module internal SettingFields =
    let field name (value: ProviderSettings option) =
        match value with
        | None -> ""
        | Some value ->
            match name with
            | SettingField.Kind -> value.kind.key
            | SettingField.Model -> value.model
            | SettingField.BaseUrl -> value.base_url
            | SettingField.KeyEnvironment -> defaultArg value.key_env ""
            | SettingField.AuthFile -> defaultArg value.auth_file ""
            | SettingField.ContextWindow -> string<int64> value.context_window
            | SettingField.MaxTokens -> string<int64> value.max_tokens
            | SettingField.ReasoningEffort -> defaultArg value.reasoning_effort ""
            | _ -> ""

    let savedField name settings =
        match name with
        | SettingField.LocalRoot ->
            settings
            |> Option.bind (fun value -> value.local.saved_root)
            |> Option.defaultValue ""
        | _ -> field name (settings |> Option.map _.saved)

/// Saved-default edits retain the version the user reviewed, independent of later replies.
type ConfigurationDraft =
    { version: string
      fields: Set<SettingField>
      selectedField: SettingField option }

module ConfigurationDraft =
    let private edit (name: SettingField) (draft: string) =
        let value = if draft = "" then None else Some draft

        let integer create =
            match value with
            | None -> Ok(create None)
            | Some text ->
                match
                    Int64.TryParse(text, Globalization.NumberStyles.Integer, Globalization.CultureInfo.InvariantCulture)
                with
                | true, number -> Ok(create (Some number))
                | _ -> Error(name.key + " must be an integer.")

        match name with
        | SettingField.Kind ->
            match value with
            | None -> Ok(SettingEdit.Kind None)
            | Some value -> ProviderKind.tryParse value |> Result.map (Some >> SettingEdit.Kind)
        | SettingField.Model -> Ok(SettingEdit.Model value)
        | SettingField.BaseUrl -> Ok(SettingEdit.BaseUrl value)
        | SettingField.KeyEnvironment -> Ok(SettingEdit.KeyEnvironment value)
        | SettingField.AuthFile -> Ok(SettingEdit.AuthFile value)
        | SettingField.ReasoningEffort -> Ok(SettingEdit.ReasoningEffort value)
        | SettingField.LocalRoot -> Ok(SettingEdit.LocalRoot value)
        | SettingField.ContextWindow -> integer SettingEdit.ContextWindow
        | SettingField.MaxTokens -> integer SettingEdit.MaxTokens
        | _ -> Error "This field is a Session binding, not a saved default."

    let set version name draft =
        let draft =
            defaultArg
                draft
                { version = version
                  fields = Set.empty
                  selectedField = None }

        { draft with
            fields = draft.fields.Add name }

    let request values draft =
        if String.IsNullOrEmpty draft.version then
            Error "Load configuration before editing defaults."
        elif values |> Map.isEmpty then
            Error "No settings were supplied."
        else
            // Preserve field order at the outgoing protocol boundary.
            (Ok [], values |> Map.toList |> List.sortBy (fun (field: SettingField, _) -> field.key))
            ||> List.fold (fun result (name, value) ->
                result
                |> Result.bind (fun edits -> edit name value |> Result.map (fun edit -> edit :: edits)))
            |> Result.map (fun edits -> SettingsRequest.SetDefaults(draft.version, List.rev edits))

/// Conversation panel state for item inspection, settings drafts, and cached browsers.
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

type SettingsPanelDraftState =
    { defaultsDraft: ConfigurationDraft option
      scope: SettingsScope
      editingSessionBudget: bool
      selectedSessionField: SettingField option }

    member this.ActiveField =
        if this.scope = SettingsScope.Defaults then
            this.defaultsDraft |> Option.bind _.selectedField
        else
            this.selectedSessionField

module SettingsPanelDraftState =
    let empty =
        { defaultsDraft = None
          scope = SettingsScope.Session
          editingSessionBudget = false
          selectedSessionField = None }

type SavedBrowserCache =
    { workspaceOwner: (string * string) option
      browsers: Map<PanelKind, ClientPanel> }

module SavedBrowserCache =
    let empty =
        { workspaceOwner = None
          browsers = Map.empty }

    let ensureWorkspace owner cache =
        if cache.workspaceOwner = Some owner then
            cache
        else
            let keepReader =
                cache.browsers.TryFind PanelKind.Reader
                |> Option.bind _.reader
                |> Option.exists (fun reader -> reader.source = ReaderSource.Capture)

            let browsers = cache.browsers.Remove(PanelKind.Files).Remove(PanelKind.Changes)

            { workspaceOwner = Some owner
              browsers =
                if keepReader then
                    browsers
                else
                    browsers.Remove PanelKind.Reader }

type ConversationPanelState =
    { item: ItemInspectionState
      selectedCall: string
      settings: SettingsPanelDraftState
      browserCache: SavedBrowserCache }

[<RequireQualifiedAccess>]
type PanelAction =
    | SetField of PanelField * TextEditor
    | SetFieldText of PanelField * string
    | EditDefault of field: SettingField * editor: TextEditor * version: string
    | SelectDefaultField of field: SettingField * value: string * version: string
    | ReviewDefaults of version: string
    | DiscardDefaults
    | SetPart of int option
    | SetSettingsScope of SettingsScope
    | SelectSessionBudget of string
    | SelectSessionField of SettingField * string
    | ClearSelectedField
    | SelectList of PanelListKey * string
    | SetAttentionOnly of bool
    | SetStateFilter of SessionRunState option
    | SetStaged of bool
    | SetWorkspaceOptions of bool
    | SetShowIgnored of bool
    | SetFocusedSession of string option
    | ToggleExpandedSession of string
    | SetFileSearch of query: string * directory: string


module PanelViewState =
    let update action (model: PanelViewState) =
        match action with
        | PanelAction.SelectList(key, value) ->
            { model with
                listSelections = model.listSelections.Add(key, value) }
        | PanelAction.SetAttentionOnly value -> { model with attentionOnly = value }
        | PanelAction.SetStateFilter value -> { model with stateFilter = value }
        | PanelAction.SetStaged value -> { model with staged = value }
        | PanelAction.SetWorkspaceOptions value -> { model with workspaceOptions = value }
        | PanelAction.SetShowIgnored value -> { model with showIgnored = value }
        | PanelAction.SetFocusedSession id -> { model with focusedSessionId = id }
        | PanelAction.ToggleExpandedSession id ->
            { model with
                expandedSessions =
                    if model.expandedSessions.Contains id then
                        model.expandedSessions.Remove id
                    else
                        model.expandedSessions.Add id }
        | PanelAction.SetFileSearch(query, directory) ->
            { model with
                fileSearch = query
                fileSearchDirectory = directory }
        | _ -> model


    let resetWorkspace (model: PanelViewState) =
        { model with
            listSelections = Map.empty
            fileSearch = ""
            fileSearchDirectory = "." }

module ConversationPanelState =
    let empty =
        { item = ItemInspectionState.empty
          selectedCall = ""
          settings = SettingsPanelDraftState.empty
          browserCache = SavedBrowserCache.empty }

    let ensureWorkspace owner (model: ConversationPanelState) =
        let browserCache = SavedBrowserCache.ensureWorkspace owner model.browserCache

        if obj.ReferenceEquals(browserCache, model.browserCache) then
            model
        else
            { model with
                browserCache = browserCache }

/// A projection of the pending protocol request, not separately stored state.
type RecordRead =
    { source: RetainedEntry
      field: RecordField
      offset: int64 }

type PendingCopy =
    { target: string
      source: RetainedEntry
      field: CopyContent }

type ContentReadTarget =
    { entry: string
      record: RecordId option
      part: int }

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
    | ContentBytes of ContentReadTarget
    | Capture of draft: (EditorKey * int64 * int * int) option
    | SettingsRead of panel: PanelKind
    | Configuration
    | SessionMetadata
    | Default

type PendingRequest =
    {
        target: string
        view: int64 option
        context: RequestContext
        /// Latest request for this operation and source; older receipts still retire independently.
        current: bool
        request: Request
    }

    member this.operation =
        match this.context with
        | RequestContext.Configuration -> ClientOperation.Configuration
        | RequestContext.SessionMetadata -> ClientOperation.SessionMetadata
        | _ -> ClientOperation.ofRequest this.request

    member this.messageOrigin =
        match this.context with
        | RequestContext.Message origin -> origin
        | _ -> MessageOrigin.Composer

    member this.recordRead =
        match this.request with
        | Request.ReadHistory(_, { view = HistoryReadView.RecordText(record, Some entry, field, range) }) ->
            Some
                { source = { record = record; entry = entry }
                  field = field
                  offset = range.offset }
        | _ -> None

    member this.contentRead =
        match this.request, this.context with
        | Request.ReadHistory(_, { view = HistoryReadView.ContentBytes(digest, range) }),
          RequestContext.ContentBytes target -> Some(target, digest, range)
        | _ -> None

    member this.referenceDraft =
        match this.context with
        | RequestContext.Capture draft -> draft
        | _ -> None

type SubmittedDraft =
    { references: CapturedContent list
      editor: (TextEditor * int64) option
      recoveryPresented: bool }

type RecoveredDraft =
    { target: string
      text: string
      references: CapturedContent list
      editor: TextEditor
      admission: AdmissionState }

type RetainedNewerDraft =
    { recovered: RecoveredDraft
      editor: TextEditor
      references: CapturedContent list }

type DraftRecoveryStore =
    { submitted: Map<string, SubmittedDraft>
      recovered: Map<string, RecoveredDraft>
      retainedNewer: Map<string, RetainedNewerDraft> }

module DraftRecoveryStore =
    let empty =
        { submitted = Map.empty
          recovered = Map.empty
          retainedNewer = Map.empty }

type CapabilityView =
    { query: string
      entries: CapabilityEntry list
      cursor: string option
      version: string
      sessionId: string
      status: CapabilityStatus
      notice: string option }

/// Focus and reading state are client values, independent of rendered controls.
type ClientFocus =
    { key: string option
      region: FocusRegion }

    member this.composerControl = this.key |> Option.bind ComposerControl.tryOfKey

type PanelReturn =
    { owner: string
      pageId: int64
      focus: ClientFocus }

type SearchReturn =
    { target: string
      pageId: int64
      bookmark: TranscriptBookmark
      expanded: Set<string> }

type ClipboardPending =
    { operation: string
      target: string
      selection: (ReaderKey * TranscriptState) option }

type OmniPaletteState =
    { editor: TextEditor
      completion: CommandCompletion }

module internal EmptyEditor =
    let value = TextEditor()

type TerminalInteractionState =
    { backtrackPrimed: bool
      clipboardPending: ClipboardPending option
      terminal: UiInteractionState
      editors: Map<EditorKey, TextEditor>
      omniPalette: OmniPaletteState option
      omniOrigin: ClientFocus option
      slashIndex: int
      slashDismissed: string option
      readers: Map<ReaderKey, TranscriptState>
      historyPositions: Map<EditorKey, string array * int>
      shellHistory: Map<string, string list>
      unreadConversations: Set<string>
      navigation: PanelReturn list
      panelOrigin: ClientFocus option
      browserFocus: Map<string * PanelKind, ClientFocus>
      searchReturn: SearchReturn option
      referenceOrigin: (string * int) option }

    member this.panelReturn = List.tryHead this.navigation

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
          terminal = UiInteractionState.Empty
          editors = Map.empty
          omniPalette = None
          omniOrigin = None
          slashIndex = 0
          slashDismissed = None
          readers = Map.empty
          historyPositions = Map.empty
          shellHistory = Map.empty
          unreadConversations = Set.empty
          navigation = []
          panelOrigin = None
          browserFocus = Map.empty
          searchReturn = None
          referenceOrigin = None }

type ClientSnapshot =
    {
        selected: string
        requestPrefix: string
        requestSequence: int64
        workdir: string
        machineName: string
        conversations: Map<string, Conversation>
        /// Conversation owners enqueue presentation work; the complete transition drains it.
        presentationUpdates: Set<string>
        sessionInstance: string option
        host: HostSnapshot option
        sessions: Map<string, SessionSnapshot>
        calls: Map<string, CallSnapshot>
        pending: Map<string, PendingRequest>
        queued: Map<string, QueuedMessage list>
        messageOrder: string list
        drafts: DraftRecoveryStore
        metadataRefresh: string list
        shellInputs: Map<string, string>
        recordProgress: Map<string * RetainedEntry * RecordField, int64 * ClientText>
        pendingCopy: PendingCopy option
        conversationDefaults: SettingsSnapshot option
        capabilities: Map<string, CapabilityView>
        viewSequence: int64
        panels: Map<int64, ClientPanel>
        activePanel: int64 option
        panelStates: Map<string, ConversationPanelState>
        interaction: TerminalInteractionState
        connected: bool
        feedback: ClientFeedback
        attention: Set<string>
    }

    member this.submittedDrafts = this.drafts.submitted
    member this.recoveredDrafts = this.drafts.recovered
    member this.retainedNewerDrafts = this.drafts.retainedNewer
    member this.notice = this.feedback.notice
    member this.panel = this.activePanel |> Option.bind this.panels.TryFind

    member this.focusOrigin =
        { key =
            if this.interaction.terminal.FocusedKey = "" then
                None
            else
                Some this.interaction.terminal.FocusedKey
          region = FocusRegion.ofKey this.interaction.terminal.FocusedRegion }

[<RequireQualifiedAccess>]
type ClientAction =
    | FromPage of page: int64 * actions: ClientAction list
    | AnswerQuestion of session: string * question: string * text: string
    | UpdateDirectory of page: int64 * action: DirectoryAction
    | NewSession of string
    | SelectSession of string
    | VisitSession of session: string * destination: ClientAction
    | OpenPanel of PanelKind
    | SwitchPanel of PanelKind
    | OpenAttention
    | OpenCall of string
    | OpenEvidence of RecordId
    | InspectConversationItem of id: string
    | ExitEmptyComposer
    | Escape
    | HandleInterrupt
    | DismissOrInterrupt
    | AppendToComposer of target: string * text: string
    | JumpToLatest
    | FocusRegion of FocusRegion
    | SetEditor of key: EditorKey * editor: TextEditor
    | SearchReferences of target: string
    | BacktrackEscape
    | RewindPrompt of input: string
    | ForkConversation
    | BrowseInput of direction: int
    | SubmitComposer
    | RefreshLayout
    | SetReader of key: ReaderKey * reader: TranscriptState
    | OpenOmniPalette
    | SetOmniPalette of OmniPaletteState
    | CloseOmniPalette
    | MoveSlash of int
    | DismissSlash of string
    | RevealSearchResult of HistoryTarget
    | ReturnToSearch
    | InsertComposerText of string
    | UpdatePanel of owner: PanelOwner * PanelAction
    | ClosePanel
    | RestorePanel of int64
    | OpenWorkspace
    | InspectReference of string
    | ShowConversation
    | SendMessage of id: string * text: string
    | SubmitDraft of
        id: string *
        target: string *
        editorKey: EditorKey *
        text: string *
        editorVersion: int64 *
        references: CapturedContent list
    | RetryPending of id: string
    | RestoreRecovered of id: string
    | ReturnNewerDraft of id: string
    | RefreshSelectedSessionMetadata
    | RefreshGitBranch
    | CopyRecovered of id: string
    | RefreshCapabilities of query: string * cursor: string option
    | QuerySessions of SessionsQuery
    | QueryWorkspace of WorkspaceRequest
    | QuerySettings of SettingsRequest
    | QueryHistory of request: HistoryRead
    | QueryConfiguration
    | ApplyDefaults
    | SendRequest of request: Request
    | SendControl of ControlRequest
    | RenameSession of string
    | LoadHistory of cursor: string option * around: HistoryTarget option
    | LoadRecordText of displayId: string * field: RecordField
    | LoadContentPart of displayId: string * index: int
    | ClearReveal of HistoryTarget
    | ToggleDetails of string
    | SetBinding of workdir: string option * model: string option * effort: string option
    | ClearEffort
    | SetShellMode of bool
    | SetShellSharing of bool
    | RunShell of id: string * command: string
    | Interrupt
    | StopAgent
    | CompactContext
    /// Switches the selected Session to the next permission mode: default, accept edits, plan, auto.
    | CyclePermissionMode
    | RemoveReference of string
    | CopyLatest
    | CopySelection of readerKey: ReaderKey
    | CopyItem of displayId: string * content: CopyContent
    | Copy of string
    | ValidationFailed of action: ClientOperation * text: string
    | Notice of string
    | Progress of string
    | DismissNotice
    | Quit
    | QuitAgent

[<RequireQualifiedAccess>]
type ClientEvent =
    | Act of ClientAction
    | Received of Notification
    | Disconnected of string
    | Reconnected
    | ReferenceSearchDue of target: string * editorKey: EditorKey * version: int64 * query: string
    | ClipboardStarted of operation: string * target: string * selection: (ReaderKey * TranscriptState) option
    | ClipboardFinished of operation: string * target: string * result: Result<unit, string>
    | SelectionCopied of readerKey: ReaderKey * snapshot: TranscriptState
    | ShellOutput of target: string * id: string * text: string
    | ShellFinished of target: string * id: string * share: bool * result: ShellResult
    | GitBranchRead of target: string * id: string * directory: string * branch: string option

[<RequireQualifiedAccess>]
type ClientEffect =
    | DelayReferenceSearch of target: string * editorKey: EditorKey * version: int64 * query: string
    | Send of Request
    | Copy of string
    | CopySelection of readerKey: ReaderKey * snapshot: TranscriptState
    | RunShell of target: string * id: string * directory: string * command: string * share: bool
    | InterruptShell of string
    | ReadGitBranch of target: string * id: string * directory: string
    | Quit
    | QuitAgent

/// Each retained page has one state record. Navigation and requests hold its identity.
module internal ClientPanels =
    let configurationNames = [ PanelKind.Settings; PanelKind.Model; PanelKind.Setup ]

    let isActive id (state: ClientSnapshot) =
        state.activePanel = Some id
        && (state.panels.TryFind id
            |> Option.exists (fun panel -> panel.owner = state.selected))

    let update id transform (state: ClientSnapshot) =
        { state with
            panels = state.panels |> Map.change id (Option.map transform) }

    /// A conversation's reader page lives in exactly one place: the active page,
    /// another retained page, or the conversation's saved browser snapshot.
    let readerPanel target (state: ClientSnapshot) =
        state.panel
        |> Option.filter (fun panel -> panel.owner = target && panel.name = PanelKind.Reader)
        |> Option.orElseWith (fun () ->
            state.panels
            |> Map.values
            |> Seq.tryFind (fun panel -> panel.owner = target && panel.name = PanelKind.Reader))
        |> Option.orElseWith (fun () ->
            state.panelStates.TryFind target
            |> Option.bind (fun model -> model.browserCache.browsers.TryFind PanelKind.Reader))

    /// Apply one change to every reader page, wherever it is retained.
    let mapReaders transform (state: ClientSnapshot) =
        { state with
            panels =
                state.panels
                |> Map.map (fun _ panel ->
                    if panel.name = PanelKind.Reader then
                        transform panel
                    else
                        panel)
            panelStates =
                state.panelStates
                |> Map.map (fun _ model ->
                    match model.browserCache.browsers.TryFind PanelKind.Reader with
                    | Some panel ->
                        { model with
                            browserCache =
                                { model.browserCache with
                                    browsers = model.browserCache.browsers.Add(PanelKind.Reader, transform panel) } }
                    | None -> model) }

    let private openWith reuse name data (state: ClientSnapshot) =
        let id = state.viewSequence + 1L

        let model =
            state.panelStates.TryFind state.selected
            |> Option.defaultValue ConversationPanelState.empty

        let panel =
            (if reuse then
                 model.browserCache.browsers.TryFind name
                 |> Option.orElseWith (fun () ->
                     if TerminalLayout.isBrowser name || name = PanelKind.Reader then
                         state.panels
                         |> Map.values
                         |> Seq.tryFind (fun p -> p.owner = state.selected && p.name = name)
                         |> Option.map (fun p ->
                             if name = PanelKind.Reader then
                                 p
                             else
                                 { p with request = None })
                     else
                         None)
             else
                 None)
            |> Option.defaultWith (fun () ->
                { ClientPanel.create state.selected name data with
                    viewIdentity = id
                    saveOnClose = reuse })

        { state with
            viewSequence = id
            activePanel = Some id
            panels = state.panels.Add(id, panel)
            panelStates =
                state.panelStates.Add(
                    state.selected,
                    { model with
                        browserCache =
                            { model.browserCache with
                                browsers =
                                    if reuse then
                                        model.browserCache.browsers.Remove name
                                    else
                                        model.browserCache.browsers } }
                ) }

    let openPanel name data state = openWith true name data state
    let openFresh name data state = openWith false name data state

    let map transform (state: ClientSnapshot) =
        { state with
            panels = state.panels |> Map.map (fun _ panel -> transform panel.owner panel) }

    let mapConfiguration transform state =
        map
            (fun target panel ->
                if List.contains panel.name configurationNames then
                    transform target panel
                else
                    panel)
            state

    let forTarget target (state: ClientSnapshot) =
        state.panels
        |> Map.values
        |> Seq.filter (fun panel -> panel.owner = target)
        |> Seq.toList

    let pending target id (state: ClientSnapshot) =
        state.pending.TryFind id
        |> Option.filter (fun request -> request.target = target)
        |> Option.bind _.view
        |> Option.bind (fun view ->
            state.panels.TryFind view
            |> Option.orElseWith (fun () ->
                state.panels
                |> Map.values
                |> Seq.tryFind (fun p -> p.owner = target && p.name = PanelKind.Reader && p.viewIdentity = view))
            |> Option.orElseWith (fun () ->
                state.panelStates.TryFind target
                |> Option.bind (fun m -> m.browserCache.browsers.TryFind PanelKind.Reader)
                |> Option.filter (fun p -> p.viewIdentity = view)))
        |> Option.filter (fun panel -> panel.request = Some id)

    let reply (pending: PendingRequest) id transform state =
        match pending.view with
        | Some view ->
            if state.panels.ContainsKey view then
                update view (fun panel -> if panel.request = Some id then transform panel else panel) state
            else
                match
                    state.panels
                    |> Map.tryPick (fun k p ->
                        if
                            p.owner = pending.target
                            && p.name = PanelKind.Reader
                            && p.viewIdentity = view
                            && p.request = Some id
                        then
                            Some k
                        else
                            None)
                with
                | Some k -> update k transform state
                | None ->
                    { state with
                        panelStates =
                            state.panelStates
                            |> Map.change
                                pending.target
                                (Option.map (fun model ->
                                    match model.browserCache.browsers.TryFind PanelKind.Reader with
                                    | Some panel when panel.viewIdentity = view && panel.request = Some id ->
                                        { model with
                                            browserCache =
                                                { model.browserCache with
                                                    browsers =
                                                        model.browserCache.browsers.Add(
                                                            PanelKind.Reader,
                                                            transform panel
                                                        ) } }
                                    | _ -> model)) }
        | None -> state

    let retain (state: ClientSnapshot) =
        let live =
            [ yield! Option.toList state.activePanel
              for frame in state.interaction.navigation do
                  yield frame.pageId
              match state.interaction.searchReturn with
              | Some returning -> yield returning.pageId
              | None -> () ]
            |> Set.ofList

        let retained, dismissed =
            state.panels |> Map.partition (fun id _ -> live.Contains id)

        let owners =
            retained
            |> Map.values
            |> Seq.map (fun panel -> panel.owner, panel.name)
            |> Set.ofSeq

        let models =
            (state.panelStates, dismissed)
            ||> Map.fold (fun models _ panel ->
                if
                    panel.saveOnClose
                    && (TerminalLayout.isBrowser panel.name || panel.name = PanelKind.Reader)
                    && not (owners.Contains(panel.owner, panel.name))
                then
                    let model =
                        models.TryFind panel.owner |> Option.defaultValue ConversationPanelState.empty

                    models.Add(
                        panel.owner,
                        { model with
                            browserCache =
                                { model.browserCache with
                                    browsers =
                                        model.browserCache.browsers.Add(
                                            panel.name,
                                            if panel.name = PanelKind.Reader then
                                                panel
                                            else
                                                { panel with request = None }
                                        ) } }
                    )
                else
                    models)

        let view = state.interaction.terminal.View

        let prefixes =
            seq {
                yield! retained |> Map.values

                for model in models |> Map.values do
                    yield! model.browserCache.browsers |> Map.values
            }
            |> Seq.map _.viewPrefix
            |> Set.ofSeq

        let keep (key: string) _ =
            not (key.StartsWith("page:", StringComparison.Ordinal))
            || prefixes
               |> Set.exists (fun prefix -> key.StartsWith(prefix, StringComparison.Ordinal))

        { state with
            panelStates = models
            interaction =
                { state.interaction with
                    terminal =
                        { state.interaction.terminal with
                            View =
                                { view with
                                    Lists = view.Lists |> Map.filter keep
                                    Scrolls = view.Scrolls |> Map.filter keep } } }
            panels =
                retained
                |> Map.map (fun _ panel ->
                    { panel with
                        request = panel.request |> Option.filter state.pending.ContainsKey }) }

type ClientCommand =
    { name: string
      purpose: string
      action: ClientAction }

module ClientCommands =
    let registry =
        [ { name = "New session"
            purpose = "New conversation"
            action = ClientAction.NewSession "" }
          { name = "Sessions"
            purpose = "Switch Session"
            action = ClientAction.OpenPanel PanelKind.Sessions }
          { name = "Model"
            purpose = "Model & reasoning"
            action = ClientAction.OpenPanel PanelKind.Model }
          { name = "Settings"
            purpose = "Session & global configuration"
            action = ClientAction.OpenPanel PanelKind.Settings }
          { name = "Files"
            purpose = "Workspace files"
            action = ClientAction.OpenPanel PanelKind.Files }
          { name = "Changes"
            purpose = "Git changes & diffs"
            action = ClientAction.OpenPanel PanelKind.Changes }
          { name = "Workspace"
            purpose = "Workspace files & diffs"
            action = ClientAction.OpenWorkspace }
          { name = "Tools"
            purpose = "Allowed tools & host capabilities"
            action = ClientAction.OpenPanel PanelKind.Tools }
          { name = "Status"
            purpose = "Session, connection & usage"
            action = ClientAction.OpenPanel PanelKind.Status }
          { name = "Search"
            purpose = "Find messages in conversation"
            action = ClientAction.OpenPanel PanelKind.Search }
          { name = "Edit previous prompt"
            purpose = "Rewind & edit prompt"
            action = ClientAction.OpenPanel PanelKind.Rewind }
          { name = "Fork conversation"
            purpose = "Branch into new Session"
            action = ClientAction.ForkConversation }
          { name = "Compact context"
            purpose = "Compact model context"
            action = ClientAction.CompactContext }
          { name = "Permission mode"
            purpose = "Cycle default, accept edits, plan, auto"
            action = ClientAction.CyclePermissionMode }
          { name = "Copy reply"
            purpose = "Copy last reply"
            action = ClientAction.CopyLatest }
          { name = "Shell"
            purpose = "Local shell mode"
            action = ClientAction.SetShellMode true }
          { name = "Message"
            purpose = "Agent message mode"
            action = ClientAction.SetShellMode false }
          { name = "Answer question"
            purpose = "Pending question or approval"
            action = ClientAction.OpenPanel PanelKind.Question }
          { name = "Warnings"
            purpose = "Notices & failures"
            action = ClientAction.OpenPanel PanelKind.Notice }
          { name = "Rename session"
            purpose = "Session title"
            action = ClientAction.OpenPanel PanelKind.Rename }
          { name = "Stop"
            purpose = "Stop execution"
            action = ClientAction.StopAgent }
          { name = "Close session"
            purpose = "End Session"
            action = ClientAction.OpenPanel PanelKind.Close }
          { name = "Help"
            purpose = "Keyboard shortcuts"
            action = ClientAction.OpenPanel PanelKind.Help }
          { name = "Quit"
            purpose = "Leave client"
            action = ClientAction.Quit }
          { name = "Quit agent"
            purpose = "Stop agent & all Sessions"
            action = ClientAction.QuitAgent } ]

    let forState (state: ClientSnapshot) =
        registry
        |> List.map (fun command ->
            if command.action <> ClientAction.Quit then
                command
            else
                { command with
                    purpose =
                        match state.host |> Option.map _.mode with
                        | Some HostMode.Standalone -> "Stop this agent and all its Sessions"
                        | Some HostMode.Shared -> "Disconnect; shared agent work continues"
                        | None -> "Leave client" })
