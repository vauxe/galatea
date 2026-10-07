namespace Galatea.Tui

open System
open System.IO
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open Galatea.Protocol
open Galatea.Terminal

module ClientJson =
    let field name (value: JsonElement) =
        if value.ValueKind = JsonValueKind.Object then
            match value.TryGetProperty(name: string) with
            | true, found -> Some found
            | _ -> None
        else
            None

    let text name value =
        field name value
        |> Option.bind (fun item ->
            if item.ValueKind = JsonValueKind.String then
                Option.ofObj (item.GetString())
            else
                None)
        |> Option.defaultValue ""

    let number name value =
        field name value
        |> Option.bind (fun item ->
            if item.ValueKind <> JsonValueKind.Number then
                None
            else
                match item.TryGetInt64() with
                | true, n -> Some n
                | _ -> None)
        |> Option.defaultValue 0L

    let flag name value =
        field name value
        |> Option.exists (fun item -> item.ValueKind = JsonValueKind.True)

    let array name value =
        field name value
        |> Option.filter (fun item -> item.ValueKind = JsonValueKind.Array)
        |> Option.map (fun item -> item.EnumerateArray() |> Seq.map _.Clone() |> Seq.toList)
        |> Option.defaultValue []

    let value (text: string) = JsonSerializer.SerializeToElement text
    let boolean (value: bool) = JsonSerializer.SerializeToElement value
    let integer (value: int64) = JsonSerializer.SerializeToElement value
    let empty = JsonSerializer.SerializeToElement {| |}

    let objectValue (fields: (string * JsonElement) list) =
        let result = JsonObject()

        for name, value in fields do
            result[name] <- JsonNode.Parse(value.GetRawText())

        JsonSerializer.SerializeToElement result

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

    let listed (session: JsonElement) =
        name (ClientJson.text "title" session |> meaningful) (ClientJson.text "preview" session)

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
                let mutable remaining = chunks
                let mutable added = total - length previous
                let mutable suffix = []

                while added > 0 && not remaining.IsEmpty && remaining.Head.Length <= added do
                    let chunk = remaining.Head
                    suffix <- chunk :: suffix
                    added <- added - chunk.Length
                    remaining <- remaining.Tail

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

type ClientItem =
    { id: string
      kind: string
      label: string
      textContent: ClientText
      source: ClientItemSource
      state: string
      call: string option
      turn: string option
      attempt: string option
      record: string option
      arguments: string option
      parts: HistoryPart list
      availability: string option
      partCount: int64 option
      fullText: Map<string, string>
      contentSlices: Map<int, JsonElement>
      metadata: JsonElement option }

    member this.text = ClientText.materialize this.textContent

    member this.recordPosition =
        match this.source with
        | ClientItemSource.Record position -> Some position
        | _ -> None

type CapturedReference =
    { token: string
      label: string
      source: JsonElement }

type ClientReader =
    { kind: string
      path: string
      request: string option
      data: JsonElement option
      notice: string option }

[<RequireQualifiedAccess>]
type ClientWorkView =
    | Conversation
    | Settings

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

type Conversation =
    { session: string option
      workdir: string
      gitBranchCache: (string * string option * string option) option
      gitBranchRequest: (string * string * string option) option
      modelChoice: BindingChoice
      effortChoice: BindingChoice
      items: Map<string, ClientItem>
      displayOrder: string list
      toolDetails: Map<string, ClientItem list>
      cursor: string option
      historyLoaded: bool
      historyRequest: (string * string option) option
      desiredHistoryTarget: string option
      reveal: string option
      expanded: Set<string>
      shellMode: bool
      shareShell: bool
      shellRunning: string option
      shellPending: bool
      references: CapturedReference list
      reader: ClientReader option
      readerVisible: bool }

    member this.model = this.modelChoice.value
    member this.effort = this.effortChoice.value

/// Record revisions determine freshness; first presentation determines live order.
module ConversationItems =
    let private key (item: ClientItem) =
        item.recordPosition.IsNone, item.recordPosition, (if item.kind = "reasoning" then 0 else 1), item.id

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

    let put (item: ClientItem) (view: Conversation) =
        let order =
            if view.items.ContainsKey item.id then
                view.displayOrder
            else
                (ordered view |> List.map _.id) @ [ item.id ]

        { view with
            items = view.items.Add(item.id, item)
            displayOrder = order }

    let remove ids (view: Conversation) =
        { view with
            items = view.items |> Map.filter (fun id _ -> not (Set.contains id ids))
            displayOrder = view.displayOrder |> List.filter (fun id -> not (Set.contains id ids)) }

    /// Merge a whole page once; existing display slots never move.
    let mergeHistory items (view: Conversation) =
        let updated = { view with items = items }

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
                        .Add(newId, view.items.TryFind newId |> Option.defaultValue { item with id = newId })
                displayOrder =
                    view.displayOrder
                    |> List.map (fun id -> if id = oldId then newId else id)
                    |> List.distinct }

type ClientPanel =
    { name: string
      request: string option
      data: JsonElement option
      notice: string option }

[<RequireQualifiedAccess>]
type GoalEdit =
    | Viewing
    | Editing of baseRevision: int64 option

    member this.isEditing =
        match this with
        | GoalEdit.Editing _ -> true
        | _ -> false

    member this.baseRevision =
        match this with
        | GoalEdit.Editing revision -> revision
        | _ -> None

    member this.NeedsReview(revision) =
        this.isEditing && this.baseRevision <> revision

type GitDiffState =
    { path: string
      version: string
      text: string
      endOffset: int64
      totalBytes: int64 }

module GitDiffState =
    let empty =
        { path = ""
          version = ""
          text = ""
          endOffset = 0L
          totalBytes = 0L }

/// Local panel interaction state. The keyed model belongs to the client, not to a rendered widget.
type TerminalPanelModel =
    { fields: Map<string, string>
      fieldDrafts: Map<string * string * string * string, string>
      listSelections: Map<string, string>
      browserData: Map<string, JsonElement>
      browserScrolls: Map<string, int>
      sessionRows: Map<string, JsonElement>
      expandedSessions: Set<string>
      directories: Map<string, JsonElement list * string>
      gitStatusEntries: Map<string, JsonElement>
      gitStatusAppend: bool
      expandedDirectories: Set<string>
      directoryRoot: string
      workspaceOwner: string
      directoryRequestPath: string
      directoryAppend: bool
      directoryRequests: Map<string, string>
      sessionAppendPage: bool
      focusedSessionId: string option
      gitStatusCursor: string
      gitDiff: GitDiffState
      contextText: string
      contextId: string
      contextSelected: bool
      contextCode: string option
      selectedPartIndex: int option
      queryText: string
      sessionQuery: string
      attentionOnly: bool
      attentionPrevious: (string * string * string * bool * string option * string option * int option) option
      directoryFilter: string
      stateFilter: string
      path: string
      referenceQuery: string
      fileSearch: string
      fileSearchDirectory: string
      fileSearchResult: (string * string) option
      showIgnored: bool
      workspaceOptions: bool
      staged: bool
      selectedField: string
      lineValue: string
      selectedCall: string
      settingsScope: string
      settingsVersion: string
      goalEdit: GoalEdit
      previewSource: JsonElement }

[<RequireQualifiedAccess>]
type TerminalPanelAction =
    | SetDraft of (string * string * string * string) * string
    | SetSetupField of string * string
    | SelectList of string * string
    | SetContext of id: string * text: string * selected: bool
    | SetCodeBlock of string option
    | SetPart of int option
    | SetQuery of string
    | SetSessionQuery of string
    | SetAttentionOnly of bool
    | SetDirectoryFilter of string
    | SetStateFilter of string
    | SetPath of string
    | SetReferenceQuery of string
    | SetLine of string
    | SetCall of string
    | SetSettingsScope of string
    | SetSelectedField of (string * string * string * string) * string * string
    | SetSettingsVersion of string
    | CancelGoalEdit
    | SetStaged of bool
    | SetWorkspaceOptions of bool
    | SetShowIgnored of bool
    | SetFocusedSession of string option
    | ToggleExpandedSession of string
    | PrepareSessions of append: bool
    | ClearSessions
    | PrepareDirectory of path: string * append: bool
    | ExpandDirectory of string
    | CollapseDirectory of string
    | ClearDirectories
    | SetDirectoryRoot of string
    | PrepareGitStatus
    | PrepareGitStatusPage
    | PrepareGitDiff of string
    | SetFileSearch of query: string * directory: string

module TerminalPanelModel =
    let empty =
        { fields = Map.empty
          fieldDrafts = Map.empty
          listSelections = Map.empty
          browserData = Map.empty
          browserScrolls = Map.empty
          sessionRows = Map.empty
          expandedSessions = Set.empty
          directories = Map.empty
          gitStatusEntries = Map.empty
          gitStatusAppend = false
          expandedDirectories = Set.empty
          directoryRoot = ""
          workspaceOwner = ""
          directoryRequestPath = ""
          directoryAppend = false
          directoryRequests = Map.empty
          sessionAppendPage = false
          focusedSessionId = None
          gitStatusCursor = ""
          gitDiff = GitDiffState.empty
          contextText = ""
          contextId = ""
          contextSelected = false
          contextCode = None
          selectedPartIndex = None
          queryText = ""
          sessionQuery = ""
          attentionOnly = false
          attentionPrevious = None
          directoryFilter = ""
          stateFilter = ""
          path = "."
          referenceQuery = ""
          fileSearch = ""
          fileSearchDirectory = "."
          fileSearchResult = None
          showIgnored = false
          workspaceOptions = false
          staged = false
          selectedField = ""
          lineValue = ""
          selectedCall = ""
          settingsScope = "Session"
          settingsVersion = ""
          goalEdit = GoalEdit.Viewing
          previewSource = ClientJson.empty }

    let update action model =
        match action with
        | TerminalPanelAction.SetDraft(key, value) ->
            { model with
                fieldDrafts = model.fieldDrafts.Add(key, value) }
        | TerminalPanelAction.SetSetupField(name, value) ->
            { model with
                fields = model.fields.Add(name, value) }
        | TerminalPanelAction.SelectList(key, value) ->
            { model with
                listSelections = model.listSelections.Add(key, value) }
        | TerminalPanelAction.SetContext(id, text, selected) ->
            { model with
                contextId = id
                contextText = text
                contextSelected = selected
                contextCode = None
                selectedPartIndex =
                    if id = model.contextId then
                        model.selectedPartIndex
                    else
                        None }
        | TerminalPanelAction.SetCodeBlock value -> { model with contextCode = value }
        | TerminalPanelAction.SetPart index -> { model with selectedPartIndex = index }
        | TerminalPanelAction.SetQuery value -> { model with queryText = value }
        | TerminalPanelAction.SetSessionQuery value -> { model with sessionQuery = value }
        | TerminalPanelAction.SetAttentionOnly value -> { model with attentionOnly = value }
        | TerminalPanelAction.SetDirectoryFilter value -> { model with directoryFilter = value }
        | TerminalPanelAction.SetStateFilter value -> { model with stateFilter = value }
        | TerminalPanelAction.SetPath value -> { model with path = value }
        | TerminalPanelAction.SetReferenceQuery value -> { model with referenceQuery = value }
        | TerminalPanelAction.SetLine value -> { model with lineValue = value }
        | TerminalPanelAction.SetCall value -> { model with selectedCall = value }
        | TerminalPanelAction.SetSettingsScope value ->
            { model with
                settingsScope = value
                selectedField = "" }
        | TerminalPanelAction.SetSelectedField(key, name, value) ->
            { model with
                selectedField = name
                fieldDrafts = model.fieldDrafts.Add(key, value) }
        | TerminalPanelAction.SetSettingsVersion value -> { model with settingsVersion = value }
        | TerminalPanelAction.CancelGoalEdit ->
            { model with
                goalEdit = GoalEdit.Viewing }
        | TerminalPanelAction.SetStaged value -> { model with staged = value }
        | TerminalPanelAction.SetWorkspaceOptions value -> { model with workspaceOptions = value }
        | TerminalPanelAction.SetShowIgnored value -> { model with showIgnored = value }
        | TerminalPanelAction.SetFocusedSession id -> { model with focusedSessionId = id }
        | TerminalPanelAction.ToggleExpandedSession id ->
            { model with
                expandedSessions =
                    if model.expandedSessions.Contains id then
                        model.expandedSessions.Remove id
                    else
                        model.expandedSessions.Add id }
        | TerminalPanelAction.PrepareSessions append ->
            { model with
                sessionAppendPage = append
                sessionRows = if append then model.sessionRows else Map.empty }
        | TerminalPanelAction.ClearSessions -> { model with sessionRows = Map.empty }
        | TerminalPanelAction.PrepareDirectory(path, append) ->
            { model with
                directoryRequestPath = path
                directoryAppend = append }
        | TerminalPanelAction.ExpandDirectory path ->
            { model with
                expandedDirectories = model.expandedDirectories.Add path
                directories = model.directories.Remove path }
        | TerminalPanelAction.CollapseDirectory path ->
            { model with
                expandedDirectories = model.expandedDirectories.Remove path }
        | TerminalPanelAction.ClearDirectories -> { model with directories = Map.empty }
        | TerminalPanelAction.SetDirectoryRoot path -> { model with directoryRoot = path }
        | TerminalPanelAction.PrepareGitStatus ->
            { model with
                gitStatusAppend = false
                gitStatusCursor = "" }
        | TerminalPanelAction.PrepareGitStatusPage -> { model with gitStatusAppend = true }
        | TerminalPanelAction.PrepareGitDiff file ->
            { model with
                gitDiff = { GitDiffState.empty with path = file } }
        | TerminalPanelAction.SetFileSearch(query, directory) ->
            { model with
                fileSearch = query
                fileSearchDirectory = directory }

    let private resetWorkspace owner model =
        { model with
            workspaceOwner = owner
            browserData = Map.empty
            browserScrolls = Map.empty
            listSelections = model.listSelections.Remove("files:list").Remove("changes:list")
            directories = Map.empty
            gitStatusEntries = Map.empty
            gitStatusAppend = false
            expandedDirectories = Set.empty
            directoryRoot = ""
            directoryRequestPath = ""
            directoryAppend = false
            directoryRequests = Map.empty
            gitStatusCursor = ""
            gitDiff = GitDiffState.empty
            path = "."
            fileSearch = ""
            fileSearchDirectory = "."
            fileSearchResult = None }

    /// Applies an already accepted response once, preserving the request's paging intent.
    let reconcile owner (panel: ClientPanel option) model =
        let model =
            if model.workspaceOwner = owner then
                model
            else
                resetWorkspace owner model

        match panel with
        | None -> model
        | Some panel when panel.request.IsSome || panel.data.IsNone -> model
        | Some panel ->
            let data = panel.data.Value

            let model =
                if
                    (panel.name = "files" || panel.name = "changes")
                    && (ClientJson.field "items" data |> Option.isSome
                        || ClientJson.field "hits" data |> Option.isSome
                        || ClientJson.field "repository" data |> Option.isSome)
                then
                    { model with
                        browserData = model.browserData.Add(panel.name, data.Clone()) }
                else
                    model

            if panel.name = "sessions" then
                let rows =
                    if model.sessionAppendPage then
                        model.sessionRows
                    else
                        Map.empty

                let rows =
                    (rows, ClientJson.array "entries" data)
                    ||> List.fold (fun current item -> current.Add(ClientJson.text "session" item, item))

                { model with
                    sessionRows = rows
                    sessionAppendPage = false }
            elif ClientJson.field "items" data |> Option.isSome then
                let listed = ClientJson.text "path" data

                let old =
                    if model.directoryAppend && model.directoryRequestPath = listed then
                        model.directories.TryFind listed |> Option.map fst |> Option.defaultValue []
                    else
                        []

                let merged =
                    old @ ClientJson.array "items" data |> List.distinctBy (ClientJson.text "path")

                { model with
                    directoryRoot =
                        if model.directoryRoot = "" then
                            listed
                        else
                            model.directoryRoot
                    directories = model.directories.Add(listed, (merged, ClientJson.text "cursor" data))
                    directoryAppend = false }
            elif ClientJson.field "diff" data |> Option.isSome then
                let file = ClientJson.text "path" data
                let version = ClientJson.text "source_version" data
                let start = ClientJson.number "range_start" data
                let text = ClientJson.text "diff" data

                let next =
                    if start = 0L then
                        { model with
                            gitDiff =
                                { path = file
                                  version = version
                                  text = text
                                  endOffset = ClientJson.number "range_end" data
                                  totalBytes = ClientJson.number "total_bytes" data } }
                    elif
                        file = model.gitDiff.path
                        && version = model.gitDiff.version
                        && start = model.gitDiff.endOffset
                    then
                        { model with
                            gitDiff =
                                { model.gitDiff with
                                    text = model.gitDiff.text + text
                                    endOffset = ClientJson.number "range_end" data
                                    totalBytes = ClientJson.number "total_bytes" data } }
                    else
                        model

                { next with previewSource = data }
            elif ClientJson.field "repository" data |> Option.isSome then
                let previous =
                    if model.gitStatusAppend then
                        model.gitStatusEntries
                    else
                        Map.empty

                let entries =
                    (previous, ClientJson.array "entries" data)
                    ||> List.fold (fun current item -> current.Add(ClientJson.text "path" item, item))

                { model with
                    gitStatusEntries = entries
                    gitStatusAppend = false
                    gitStatusCursor = ClientJson.text "cursor" data }
            elif ClientJson.field "text" data |> Option.isSome then
                { model with previewSource = data }
            elif panel.name = "settings" || panel.name = "model" then
                { model with
                    settingsVersion = ClientJson.text "version" data }
            else
                model

type RecordRead =
    { entry: string
      record: string
      field: string
      offset: int64 }

type ContentRead =
    { entry: string
      record: string
      part: int
      digest: string
      offset: int64 }

[<RequireQualifiedAccess>]
type PendingPurpose =
    | RecordText of RecordRead
    | ContentBytes of ContentRead
    | Capture of draft: (string * int64 * int * int) option
    | Operation of string

    member this.operation =
        match this with
        | PendingPurpose.RecordText _ -> "record_text"
        | PendingPurpose.ContentBytes _ -> "content_bytes"
        | PendingPurpose.Capture _ -> "capture"
        | PendingPurpose.Operation name -> name

type PendingRequest =
    {
        target: string
        purpose: PendingPurpose
        /// Latest request for this operation and source; older receipts still retire independently.
        current: bool
        request: Request
    }

    member this.operation = this.purpose.operation

    member this.recordRead =
        match this.purpose with
        | PendingPurpose.RecordText read -> Some read
        | _ -> None

    member this.contentRead =
        match this.purpose with
        | PendingPurpose.ContentBytes read -> Some read
        | _ -> None

    member this.referenceDraft =
        match this.purpose with
        | PendingPurpose.Capture draft -> draft
        | _ -> None

type SubmittedDraft =
    { references: CapturedReference list
      editor: (TextEditor * int64) option
      recoveryPresented: bool }

type RecoveredDraft =
    { target: string
      text: string
      references: CapturedReference list
      editor: TextEditor
      admission: string }

type RetainedNewerDraft =
    { recovered: RecoveredDraft
      editor: TextEditor
      references: CapturedReference list }

type CapabilityView =
    { query: string
      entries: JsonElement list
      cursor: string option
      version: string
      sessionId: string
      status: string
      notice: string option }

/// Focus and reading state are client values, independent of rendered controls.
type ClientFocus = { key: string option; region: string }

type TerminalInteractionState =
    { preferences: ClientPreferences
      preferencesPending: string option
      preferencesNotice: string option
      preferenceAction: string
      terminal: UiInteractionState
      editors: Map<string, TextEditor>
      panelEditors: Map<string * string * string * string, TextEditor>
      completions: Map<string, CommandCompletion>
      readers: Map<string, TranscriptState>
      historyPositions: Map<string, string array * int>
      shellHistory: Map<string, string list>
      lastReadingRegion: Map<string, string>
      unreadConversations: Set<string>
      panelReturn: (string * ClientPanel * ClientFocus) option
      panelHistory: (string * ClientPanel * ClientFocus) list
      settingsReturn: (string * ClientPanel option * ClientFocus * (string * ClientPanel * ClientFocus) option) option
      settingsHistory: (string * ClientPanel * ClientFocus) list
      preferencesDraft: ClientPreferences option
      panelOrigin: ClientFocus option
      browserFocus: Map<string * string, ClientFocus>
      searchReturn: (string * ClientPanel * TranscriptBookmark * Set<string>) option
      referenceOrigin: (string * int) option }

module TerminalInteractionState =
    let empty =
        { preferences = ClientPreferences.defaults
          preferencesPending = None
          preferencesNotice = None
          preferenceAction = ""
          terminal = UiInteractionState.Empty
          editors = Map.empty
          panelEditors = Map.empty
          completions = Map.empty
          readers = Map.empty
          historyPositions = Map.empty
          shellHistory = Map.empty
          lastReadingRegion = Map.empty
          unreadConversations = Set.empty
          panelReturn = None
          panelHistory = []
          settingsReturn = None
          settingsHistory = []
          preferencesDraft = None
          panelOrigin = None
          browserFocus = Map.empty
          searchReturn = None
          referenceOrigin = None }

type ClientState =
    {
        selected: string
        requestPrefix: string
        requestSequence: int64
        workdir: string
        machineName: string
        conversations: Map<string, Conversation>
        sessionInstance: string option
        sessions: Map<string, SessionSnapshot>
        calls: Map<string, CallSnapshot>
        pending: Map<string, PendingRequest>
        queued: Map<string, Message list>
        messageOrder: string list
        submittedDrafts: Map<string, SubmittedDraft>
        recoveredDrafts: Map<string, RecoveredDraft>
        retainedNewerDrafts: Map<string, RetainedNewerDraft>
        metadataRefresh: string list
        shellInputs: Map<string, string>
        recordProgress: Map<string * string * string * string, int64 * ClientText>
        pendingCopy: (string * string * string * string) option
        configuration: JsonElement option
        capabilities: Map<string, CapabilityView>
        workView: ClientWorkView
        settings: ClientPanel
        panel: ClientPanel option
        panelModels: Map<string, TerminalPanelModel>
        interaction: TerminalInteractionState
        connected: bool
        feedback: ClientFeedback
        /// Cached projection of feedback for the current Session.
        notice: string option
        attention: Set<string>
    }

[<RequireQualifiedAccess>]
type ClientAction =
    | NewSession of string
    | SelectSession of string
    | VisitSession of session: string * destination: ClientAction
    | OpenPanel of string
    | OpenAttention
    | OpenCall of string
    | OpenEvidence of string
    | SetEditor of key: string * editor: TextEditor
    | SearchReferences of target: string
    | BrowseInput of direction: int
    | SubmitComposer
    | RefreshLayout
    | SetReader of key: string * reader: TranscriptState
    | SetReaderLayouts of Map<string, TranscriptState>
    | SetPanelEditor of key: (string * string * string * string) * editor: TextEditor
    | SetCompletion of key: string * completion: CommandCompletion
    | LoadPreferences of Result<ClientPreferences, string>
    | EditPreferences of ClientPreferences option
    | SelectPreferenceAction of string
    | TerminalInteractionChanged of UiInteractionState
    | ReadingRegionChanged of string
    | RevealSearchResult of string
    | ReturnToSearch
    | InsertComposerText of string
    | ResolveCall of call: string * result: Resolution
    | UpdatePanel of target: string * TerminalPanelAction
    | ClosePanel
    | RestorePanel of ClientPanel
    | OpenWorkspace
    | InspectReference of string
    | CloseReader
    | ShowConversation
    | OpenSettings
    | CloseSettings
    | SendMessage of id: string * text: string
    | SubmitDraft of
        id: string *
        target: string *
        editorKey: string *
        text: string *
        editorVersion: int64 *
        references: CapturedReference list
    | RetryPending of id: string
    | RestoreRecovered of id: string
    | ReturnNewerDraft of id: string
    | RefreshSelectedSessionMetadata
    | RefreshGitBranch
    | CopyRecovered of id: string
    | RefreshCapabilities of query: string * cursor: string option
    | BeginGoalEdit
    | ReviewGoalEdit
    | ApplyGoalEdit
    | QuerySessions of SessionsQuery
    | CreateRequest of request: RequestOperation * operation: string * fields: (string * JsonElement) list
    | SendRequest of operation: string * request: Request
    | RenameSession of string
    | LoadHistory of cursor: string option * around: string option
    | LoadRecordText of displayId: string * field: string
    | LoadContentPart of displayId: string * index: int
    | ClearReveal of string
    | ToggleDetails of string
    | SetBinding of workdir: string option * model: string option * effort: string option
    | ClearEffort
    | SetShellMode of bool
    | SetShellSharing of bool
    | RunShell of id: string * command: string
    | Interrupt
    | RemoveReference of string
    | CopyLatest
    | CopySelection of readerKey: string
    | CopyItem of displayId: string * field: string
    | Copy of string
    | Notice of string
    | Progress of string
    | DismissNotice
    | ChangePreferences of ClientPreferences * persist: bool
    | Quit

[<RequireQualifiedAccess>]
type ClientEvent =
    | Act of ClientAction
    | Received of Notification
    | Disconnected of string
    | Reconnected
    | ReferenceSearchDue of target: string * editorKey: string * version: int64 * query: string
    | SelectionCopied of readerKey: string * snapshot: TranscriptState
    | PreferencesSaved of operation: string * Result<unit, string>
    | ShellOutput of target: string * id: string * text: string
    | ShellFinished of target: string * id: string * share: bool * result: ShellResult
    | GitBranchRead of target: string * id: string * directory: string * branch: string option

[<RequireQualifiedAccess>]
type ClientEffect =
    | DelayReferenceSearch of target: string * editorKey: string * version: int64 * query: string
    | SavePreferences of operation: string * ClientPreferences
    | Send of Request
    | Copy of string
    | CopySelection of readerKey: string * snapshot: TranscriptState
    | RunShell of target: string * id: string * directory: string * command: string * share: bool
    | InterruptShell of string
    | ReadGitBranch of target: string * id: string * directory: string
    | Quit

type ClientCommand =
    { name: string
      purpose: string
      slash: string option
      action: ClientAction }

module ClientCommands =
    let registry =
        [ { name = "New session"
            purpose = "Start a new conversation; keep history and running work"
            slash = Some "/clear"
            action = ClientAction.NewSession "" }
          { name = "Sessions"
            purpose = "Find a root or child conversation"
            slash = Some "/sessions"
            action = ClientAction.OpenPanel "sessions" }
          { name = "Rename session"
            purpose = "Give the current Session a title"
            slash = Some "/rename"
            action = ClientAction.OpenPanel "rename" }
          { name = "Workspace"
            purpose = "Open the last inspected file or browse files"
            slash = None
            action = ClientAction.OpenWorkspace }
          { name = "Files"
            purpose = "Browse workspace files"
            slash = None
            action = ClientAction.OpenPanel "files" }
          { name = "Changes"
            purpose = "Review Git changes"
            slash = Some "/diff"
            action = ClientAction.OpenPanel "changes" }
          { name = "Status"
            purpose = "Inspect current Session, connection, model, and usage"
            slash = Some "/status"
            action = ClientAction.OpenPanel "status" }
          { name = "Tools and access"
            purpose = "Inspect selected tools, availability, and access"
            slash = Some "/tools"
            action = ClientAction.OpenPanel "tools" }
          { name = "Warnings"
            purpose = "Inspect unresolved notices and failures"
            slash = Some "/warnings"
            action = ClientAction.OpenPanel "notice" }
          { name = "Search"
            purpose = "Find messages in this conversation"
            slash = Some "/search"
            action = ClientAction.OpenPanel "search" }
          { name = "Model"
            purpose = "Choose model and reasoning effort"
            slash = Some "/model"
            action = ClientAction.OpenPanel "model" }
          { name = "Settings"
            purpose = "Session, defaults, and interface preferences"
            slash = Some "/settings"
            action = ClientAction.OpenSettings }
          { name = "Copy reply"
            purpose = "Copy last reply"
            slash = Some "/copy"
            action = ClientAction.CopyLatest }
          { name = "Shell"
            purpose = "Run your own local command"
            slash = None
            action = ClientAction.SetShellMode true }
          { name = "Message"
            purpose = "Return to agent messages"
            slash = None
            action = ClientAction.SetShellMode false }
          { name = "Pause"
            purpose = "Stop starting new agent work"
            slash = None
            action = ClientAction.OpenPanel "pause" }
          { name = "Resume"
            purpose = "Continue paused agent work"
            slash = None
            action = ClientAction.OpenPanel "resume" }
          { name = "Stop"
            purpose = "Cancel agent execution"
            slash = None
            action = ClientAction.OpenPanel "cancel" }
          { name = "Close session"
            purpose = "End this Session"
            slash = None
            action = ClientAction.OpenPanel "close" }
          { name = "Goal"
            purpose = "Set or clear automatic continuation"
            slash = Some "/goal"
            action = ClientAction.OpenPanel "goal" }
          { name = "Budget"
            purpose = "Set the Session token budget"
            slash = None
            action = ClientAction.OpenPanel "budget" }
          { name = "Compact context"
            purpose = "Summarize model context"
            slash = Some "/compact"
            action = ClientAction.OpenPanel "compact" }
          { name = "Help"
            purpose = "Keys and interaction guidance"
            slash = Some "/help"
            action = ClientAction.OpenPanel "help" }
          { name = "Quit"
            purpose = "Leave this client; agent work continues"
            slash = Some "/quit"
            action = ClientAction.Quit } ]

    let parse (text: string) =
        let command = text.Trim()

        if command.StartsWith("/rename ", StringComparison.Ordinal) then
            Some(ClientAction.RenameSession(command.Substring(8)))
        else
            registry
            |> List.tryPick (fun entry ->
                if entry.slash = Some command then
                    Some entry.action
                else
                    None)

module ClientState =
    let accepts event (state: ClientState) =
        match event with
        | ClientEvent.Received notification ->
            match Response.key notification with
            | Some(id, _) ->
                state.pending.TryFind id
                |> Option.forall (fun pending -> Response.matches pending.request notification)
            | None -> true
        | _ -> true

    let private directoryKey workdir path =
        try
            Path.GetFullPath(path, Path.GetFullPath workdir)
        with
        | :? ArgumentException
        | :? NotSupportedException -> path

    /// Count both deferred creation messages and sent messages awaiting admission.
    /// Accepted messages waiting for a model reply do not consume this capacity.
    let messageAdmissionLimit = 128

    let hasPendingCapture target (state: ClientState) =
        state.pending
        |> Map.exists (fun _ pending -> pending.target = target && pending.operation = "capture")

    let hasPendingMetadata target (state: ClientState) =
        state.pending
        |> Map.exists (fun _ pending ->
            pending.current
            && pending.operation = "session_metadata"
            && Option.forall ((=) pending.target) target)

    let hasPendingCancel target (state: ClientState) =
        state.pending
        |> Map.exists (fun _ pending ->
            pending.target = target
            && match pending.request with
               | Request.Control(_, ControlRequest.Cancel _) -> true
               | _ -> false)

    let isRestored id (state: ClientState) =
        state.submittedDrafts.TryFind id |> Option.exists _.recoveryPresented

    let private localOwner target action = "local:" + target + ":" + action

    let private operationOwner target operation = "request:" + target + ":" + operation

    let metadataFailure target (state: ClientState) =
        state.feedback.conditions.TryFind(operationOwner target "session_metadata")
        |> Option.map _.text

    let private requestOwner (pending: PendingRequest) =
        let owner = operationOwner pending.target pending.operation

        match pending.request with
        | Request.Message message -> "message:" + pending.target + ":" + message.id
        | Request.ReadHistory(_, read) ->
            let source =
                match read.view with
                | HistoryReadView.ContentBytes(digest, _) -> [ digest ]
                | HistoryReadView.RecordText(record, entry, field, _) -> [ record; defaultArg entry ""; field ]
                | HistoryReadView.Conversation _ -> []

            owner + ":" + JsonSerializer.Serialize source
        | Request.Execute(_, _, body) ->
            let fields, source =
                match pending.operation, ClientJson.field "source" body with
                | "capture", Some source ->
                    [ "kind"; "id"; "path"; "field"; "base"; "target"; "range_start"; "range_end" ], source
                | "capture", None -> [ "path"; "offset"; "maximum_bytes" ], body
                | _ -> [], body

            if fields.IsEmpty then
                owner
            else
                let identity =
                    fields
                    |> List.map (fun name ->
                        ClientJson.field name source
                        |> Option.map (fun value ->
                            if value.ValueKind = JsonValueKind.String then
                                JsonSerializer.Serialize(value.GetString())
                            else
                                value.GetRawText())
                        |> Option.defaultValue "null")
                    |> JsonSerializer.Serialize
                    |> Encoding.UTF8.GetBytes
                    |> System.Security.Cryptography.SHA256.HashData
                    |> Convert.ToHexString

                owner + ":" + identity
        | _ -> owner

    let private localFeedback action text (state: ClientState) =
        let owner = localOwner state.selected action

        let feedback =
            ClientFeedback.report
                owner
                (string (state.feedback.sequence + 1L))
                (Some state.selected)
                text
                state.feedback

        { feedback with
            actionOwner = Some owner }

    let private localAction =
        function
        | ClientAction.ResolveCall _ -> Some "resolve"
        | ClientAction.RenameSession _ -> Some "rename"
        | ClientAction.SendMessage _
        | ClientAction.SubmitDraft _ -> Some "message"
        | ClientAction.BeginGoalEdit
        | ClientAction.ReviewGoalEdit
        | ClientAction.ApplyGoalEdit -> Some "goal"
        | ClientAction.CopyLatest
        | ClientAction.CopyItem _
        | ClientAction.CopySelection _
        | ClientAction.Copy _ -> Some "copy"
        | ClientAction.RunShell _ -> Some "shell"
        | ClientAction.RefreshSelectedSessionMetadata -> Some "session_metadata"
        | ClientAction.RefreshCapabilities _ -> Some "capabilities"
        | ClientAction.InspectReference _
        | ClientAction.RemoveReference _ -> Some "references"
        | ClientAction.RetryPending _ -> Some "retry"
        | ClientAction.RestoreRecovered _
        | ClientAction.ReturnNewerDraft _
        | ClientAction.CopyRecovered _ -> Some "recovery"
        | ClientAction.LoadContentPart _ -> Some "content_bytes"
        | ClientAction.CreateRequest(_, operation, _)
        | ClientAction.SendRequest(operation, _) -> Some operation
        | _ -> None

    let private requestFeedback (pending: PendingRequest) id text (state: ClientState) =
        let owner = requestOwner pending

        if pending.current then
            ClientFeedback.report owner id (Some pending.target) text state.feedback
        else
            state.feedback

    let noticeDetails (state: ClientState) =
        ClientFeedback.details state.notice state.feedback

    let panelModel state =
        state.panelModels.TryFind state.selected
        |> Option.defaultValue TerminalPanelModel.empty

    let private reconcilePanels before event state =
        let response =
            match event with
            | ClientEvent.Received(Notification.Query(_, id, data)) when not (state.pending.ContainsKey id) ->
                before.pending.TryFind id |> Option.map (fun pending -> id, pending, data)
            | _ -> None

        let updateTarget (target: string) (panel: ClientPanel option) (models: Map<string, TerminalPanelModel>) =
            match state.conversations.TryFind target with
            | None -> models
            | Some view ->
                let owner = target + "\u0000" + view.workdir
                let model = models.TryFind target |> Option.defaultValue TerminalPanelModel.empty
                models.Add(target, TerminalPanelModel.reconcile owner panel model)

        let models = updateTarget state.selected None state.panelModels

        let models =
            match response with
            | None -> models
            | Some(id, pending, data) ->
                let target = pending.target

                let selectedPanel =
                    if target = state.selected then
                        if before.panel |> Option.exists (fun panel -> panel.request = Some id) then
                            state.panel
                        elif before.settings.request = Some id then
                            Some state.settings
                        else
                            None
                    else
                        None

                let readerPanel =
                    before.conversations.TryFind target
                    |> Option.bind _.reader
                    |> Option.filter (fun reader -> reader.request = Some id)
                    |> Option.bind (fun _ -> state.conversations.TryFind target |> Option.bind _.reader)
                    |> Option.map (fun reader ->
                        { name = reader.kind
                          request = reader.request
                          data = reader.data
                          notice = reader.notice })

                let directoryListing =
                    pending.operation = "list"
                    && (before.panel
                        |> Option.exists (fun panel -> panel.name = "files" || panel.name = "reference"))

                let models =
                    updateTarget
                        target
                        (if directoryListing then
                             None
                         else
                             selectedPanel |> Option.orElse readerPanel)
                        models

                match pending.request, before.panel, state.panel with
                | Request.Execute(_, RequestOperation.Workspace _, request), Some previous, Some current when
                    pending.operation = "list"
                    && target = state.selected
                    && previous.name = current.name
                    && (current.name = "files" || current.name = "reference")
                    && (ClientJson.field "items" data |> Option.isSome)
                    ->
                    let path = ClientJson.text "path" request
                    let key = directoryKey (state.conversations[target].workdir) path
                    let model = models.TryFind target |> Option.defaultValue TerminalPanelModel.empty

                    if model.directoryRequests.TryFind key = Some id then
                        let model =
                            { model with
                                directoryRequests = model.directoryRequests.Remove key }

                        let append = ClientJson.field "cursor" request |> Option.isSome
                        let resolvedPath = ClientJson.text "path" data

                        let old =
                            if append then
                                model.directories.TryFind resolvedPath
                                |> Option.map fst
                                |> Option.defaultValue []
                            else
                                []

                        let items =
                            old @ ClientJson.array "items" data |> List.distinctBy (ClientJson.text "path")

                        let model =
                            { model with
                                directoryRoot =
                                    if model.directoryRoot = "" then
                                        resolvedPath
                                    else
                                        model.directoryRoot
                                directories =
                                    model.directories.Add(resolvedPath, (items, ClientJson.text "cursor" data)) }

                        let model =
                            if previous.request = Some id then
                                { model with
                                    browserData = model.browserData.Add(current.name, data.Clone())
                                    directoryAppend = false }
                            else
                                model

                        models.Add(target, model)
                    else
                        models
                | _ -> models

        { state with panelModels = models }

    let private fresh workdir =
        { session = None
          workdir = workdir
          gitBranchCache = None
          gitBranchRequest = None
          modelChoice = BindingChoice.Inherited None
          effortChoice = BindingChoice.Inherited None
          items = Map.empty
          displayOrder = []
          toolDetails = Map.empty
          cursor = None
          historyLoaded = false
          historyRequest = None
          desiredHistoryTarget = None
          reveal = None
          expanded = Set.empty
          shellMode = false
          shareShell = true
          shellRunning = None
          shellPending = false
          references = []
          reader = None
          readerVisible = false }

    let create workdir selector =
        { selected = selector
          requestPrefix = Guid.NewGuid().ToString("N")
          requestSequence = 0L
          workdir = workdir
          machineName = Environment.MachineName
          conversations = Map.ofList [ selector, fresh workdir ]
          sessionInstance = None
          sessions = Map.empty
          calls = Map.empty
          pending = Map.empty
          queued = Map.empty
          messageOrder = []
          submittedDrafts = Map.empty
          recoveredDrafts = Map.empty
          retainedNewerDrafts = Map.empty
          metadataRefresh = []
          shellInputs = Map.empty
          recordProgress = Map.empty
          pendingCopy = None
          configuration = None
          capabilities = Map.empty
          workView = ClientWorkView.Conversation
          settings =
            { name = "settings"
              request = None
              data = None
              notice = None }
          panel = None
          panelModels = Map.empty
          interaction = TerminalInteractionState.empty
          connected = true
          feedback = ClientFeedback.empty
          notice = None
          attention = Set.empty }

    let private draft state workdir =
        let effective =
            state.configuration
            |> Option.bind (fun configuration ->
                match ClientJson.field "project" configuration with
                | Some project when ClientJson.text "workdir" project = workdir -> Some project
                | _ -> ClientJson.field "effective" configuration)

        let setting name =
            effective |> Option.map (ClientJson.text name) |> Option.filter ((<>) "")

        { fresh workdir with
            modelChoice = BindingChoice.Inherited(setting "model")
            effortChoice = BindingChoice.Inherited(setting "reasoning_effort") }

    let conversation state = state.conversations[state.selected]

    let gitBranch state =
        let view = conversation state

        match view.gitBranchCache with
        | Some(directory, session, branch) when directory = view.workdir && session = view.session -> branch
        | _ -> None

    /// Retained diagnostic records share the same loading and copying contract as timeline items.
    let tryItem id (view: Conversation) =
        view.items.TryFind id
        |> Option.orElseWith (fun () ->
            view.toolDetails
            |> Map.toSeq
            |> Seq.collect snd
            |> Seq.tryFind (fun item -> item.id = id))

    let private mapItem id changeItem (view: Conversation) =
        { view with
            items = view.items |> Map.change id (Option.map changeItem)
            toolDetails =
                view.toolDetails
                |> Map.map (fun _ records ->
                    records |> List.map (fun item -> if item.id = id then changeItem item else item)) }

    let readerPanel state =
        (conversation state).reader
        |> Option.map (fun reader ->
            { name = reader.kind
              request = reader.request
              data = reader.data
              notice = reader.notice })

    let selectedSession state =
        match (conversation state).session with
        | Some id -> state.sessions.TryFind id
        | None ->
            state.sessions
            |> Map.toSeq
            |> Seq.map snd
            |> Seq.tryFind (fun s -> s.selector = state.selected)

    let targetFields state =
        match (conversation state).session with
        | Some id -> [ "session_id", ClientJson.value id ]
        | None -> [ "workdir", ClientJson.value (conversation state).workdir ]

    let private keyFor session state =
        state.conversations
        |> Map.toSeq
        |> Seq.tryFind (fun (key, value) -> key = session || value.session = Some session)
        |> Option.map fst
        |> Option.defaultValue session

    let private change target (transform: Conversation -> Conversation) state =
        let current =
            state.conversations.TryFind target |> Option.defaultValue (fresh state.workdir)

        let changed = transform current

        let changed =
            if current.workdir <> changed.workdir || current.session <> changed.session then
                { changed with
                    gitBranchCache = None
                    gitBranchRequest = None }
            else
                changed

        { state with
            conversations = state.conversations.Add(target, changed) }

    let private nonempty text =
        if String.IsNullOrEmpty text then None else Some text

    // The per-client namespace is chosen at initialization, outside update.
    // Allocation thereafter is part of the state transition and can be replayed.
    let private requestId state =
        let sequence = state.requestSequence + 1L

        state.requestPrefix + "-" + string sequence,
        { state with
            requestSequence = sequence }

    let query request operation fields state =
        let target =
            if Request.isSettings request then
                []
            else
                targetFields state

        ClientAction.CreateRequest(request, operation, target @ fields)

    let queryConfiguration () =
        ClientAction.CreateRequest((RequestOperation.Settings SettingsOperation.Get), "configuration", [])

    let private currentDefaults (pending: PendingRequest) state =
        pending.current
        && match pending.request with
           | Request.Execute(_, RequestOperation.Settings _, payload) ->
               match ClientJson.field "workdir" payload with
               | Some _ ->
                   state.conversations.TryFind pending.target
                   |> Option.exists (fun view ->
                       view.session.IsNone && view.workdir = ClientJson.text "workdir" payload)
               | None -> true
           | _ -> false

    let sessionQuery (model: TerminalPanelModel) =
        { SessionsQuery.empty with
            include_ended = true
            attention_only = model.attentionOnly
            query = Some model.sessionQuery
            directory = nonempty model.directoryFilter
            state = nonempty model.stateFilter }

    let control name fields state =
        let target = (conversation state).session |> Option.defaultValue state.selected

        ClientAction.CreateRequest(name, "control", ("session", ClientJson.value target) :: fields)

    let private sendAs target (purpose: PendingPurpose) request state =
        let operation = purpose.operation

        if not state.connected then
            { state with
                feedback = localFeedback operation "Disconnected; reconnect before sending." state },
            []
        else
            let id = Request.id request

            let pending =
                { target = target
                  purpose = purpose
                  request = request
                  current = true }

            let owner = requestOwner pending

            let order =
                match request with
                | Request.Message _ when not (List.contains id state.messageOrder) -> state.messageOrder @ [ id ]
                | _ -> state.messageOrder

            { state with
                messageOrder = order
                pending =
                    state.pending
                    |> Map.map (fun _ previous ->
                        if previous.current && requestOwner previous = owner then
                            { previous with current = false }
                        else
                            previous)
                    |> Map.add id pending },
            [ ClientEffect.Send request ]

    let private send target operation request state =
        let purpose =
            if operation = "capture" then
                state.interaction.referenceOrigin
                |> Option.bind (fun (owner, start) ->
                    state.interaction.editors.TryFind(owner + ":message")
                    |> Option.filter (fun editor -> owner = target && start <= editor.Cursor)
                    |> Option.map (fun editor ->
                        let mutable ending = editor.Cursor

                        while ending < editor.Length && not (Char.IsWhiteSpace editor.Text[ending]) do
                            ending <- ending + 1

                        owner + ":message", editor.Version, start, ending - start))
                |> PendingPurpose.Capture
            else
                PendingPurpose.Operation operation

        sendAs target purpose request state

    let private requestSessionMetadata target session state =
        let id, next = requestId state

        let request =
            Request.Sessions(
                id,
                { SessionsQuery.empty with
                    session_id = Some session
                    include_ended = true }
            )

        send target "session_metadata" request next

    let private sendRequest operation request state =
        let next, effects = send state.selected operation request state

        if effects.IsEmpty then
            next, effects
        else
            let id = Request.id request

            let next =
                match request, next.panel with
                | Request.Execute(_, RequestOperation.Workspace _, payload), Some panel when
                    operation = "list" && (panel.name = "files" || panel.name = "reference")
                    ->
                    let owner = next.selected + "\u0000" + (conversation next).workdir

                    let model =
                        next.panelModels.TryFind next.selected
                        |> Option.defaultValue TerminalPanelModel.empty
                        |> TerminalPanelModel.reconcile owner None

                    let path =
                        ClientJson.text "path" payload |> directoryKey (conversation next).workdir

                    { next with
                        panelModels =
                            next.panelModels.Add(
                                next.selected,
                                { model with
                                    directoryRequests = model.directoryRequests.Add(path, id) }
                            ) }
                | _ -> next

            let next =
                match request, operation with
                | Request.Execute(_, RequestOperation.Workspace _, _), ("preview" | "git_diff") when
                    next.panel |> Option.exists (fun panel -> panel.name = "reference")
                    ->
                    { next with
                        panel =
                            next.panel
                            |> Option.map (fun panel ->
                                { panel with
                                    request = Some id
                                    notice = None }) }
                | Request.Execute(_, RequestOperation.Workspace _, payload), ("preview" | "git_diff") ->
                    let kind = if operation = "preview" then "files" else "changes"
                    let path = ClientJson.text "path" payload

                    let next =
                        { next with
                            workView = ClientWorkView.Conversation
                            panel = None }

                    change
                        next.selected
                        (fun view ->
                            let previous =
                                view.reader
                                |> Option.filter (fun reader -> reader.kind = kind && reader.path = path)

                            { view with
                                readerVisible = true
                                reader =
                                    Some
                                        { kind = kind
                                          path = path
                                          request = Some id
                                          data = previous |> Option.bind _.data
                                          notice = None } })
                        next
                | Request.Execute(_, RequestOperation.Settings _, _), ("get" | "set_defaults")
                | Request.Control _, "control" when next.workView = ClientWorkView.Settings && next.panel.IsNone ->
                    { next with
                        settings =
                            { next.settings with
                                request = Some id
                                notice = None } }
                | _ ->
                    { next with
                        panel =
                            if operation = "configuration" then
                                next.panel
                            else
                                next.panel
                                |> Option.map (fun panel ->
                                    { panel with
                                        request = Some id
                                        notice = None }) }

            next, effects

    let private rename title state =
        match (conversation state).session with
        | None ->
            { state with
                feedback = localFeedback "rename" "Send a message before naming this Session." state },
            []
        | Some _ when String.IsNullOrWhiteSpace title ->
            { state with
                feedback = localFeedback "rename" "Enter a Session title." state },
            []
        | Some _ when
            state.pending
            |> Map.exists (fun _ pending -> pending.target = state.selected && pending.operation = "rename")
            ->
            { state with
                feedback = localFeedback "rename" "A rename request is already pending." state },
            []
        | Some session ->
            let id, state = requestId state

            let payload: RenameRequest = { session_id = session; title = title }

            send state.selected "rename" (Request.Rename(id, payload)) state

    let private copySourceField field =
        if field = "output" then "text" else field

    let private pendingCopyField target displayId record field state =
        state.pendingCopy
        |> Option.bind (fun (copyTarget, copyId, copyRecord, requestedField) ->
            if
                copyTarget = target
                && copyId = displayId
                && copyRecord = record
                && copySourceField requestedField = field
            then
                Some requestedField
            else
                None)

    let private loadRecordText target displayId record field offset state =
        let session = state.conversations[target].session

        let alreadyLoading =
            state.pending
            |> Map.exists (fun _ pending ->
                pending.target = target
                && (pending.recordRead
                    |> Option.exists (fun read -> read.entry = displayId && read.record = record && read.field = field)))

        match session with
        | _ when alreadyLoading -> state, []
        | None -> state, []
        | Some session ->
            let id, state = requestId state

            let request =
                Request.create
                    id
                    RequestOperation.Recall
                    [ "view", ClientJson.value "record_text"
                      "session_id", ClientJson.value session
                      "record", ClientJson.value record
                      "entry", ClientJson.value displayId
                      "field", ClientJson.value field
                      "offset", ClientJson.integer offset
                      "maximum_bytes", ClientJson.integer 16384L ]

            sendAs
                target
                (PendingPurpose.RecordText
                    { entry = displayId
                      record = record
                      field = field
                      offset = offset })
                request
                state

    let private loadContentPart target displayId record index digest offset state =
        match state.conversations[target].session with
        | None -> state, []
        | Some session ->
            let id, state = requestId state

            let request =
                Request.create
                    id
                    RequestOperation.Recall
                    [ "view", ClientJson.value "content_bytes"
                      "session_id", ClientJson.value session
                      "digest", ClientJson.value digest
                      "offset", ClientJson.integer offset
                      "maximum_bytes", ClientJson.integer 16384L ]

            sendAs
                target
                (PendingPurpose.ContentBytes
                    { entry = displayId
                      record = record
                      part = index
                      digest = digest
                      offset = offset })
                request
                state

    let private history target cursor around state =
        let view = state.conversations[target]

        match view.session with
        | None -> state, []
        | Some _ when not state.connected -> state, []
        | Some _ when view.historyRequest.IsSome -> state, []
        | Some session ->
            let id, state = requestId state

            let fields =
                [ "session_id", ClientJson.value session
                  "view", ClientJson.value "conversation"
                  "page_size", ClientJson.integer 32L ]
                @ (cursor
                   |> Option.map (fun c -> [ "cursor", ClientJson.value c ])
                   |> Option.defaultValue [])
                @ (around
                   |> Option.map (fun c -> [ "around", ClientJson.value c ])
                   |> Option.defaultValue [])

            let next =
                change
                    target
                    (fun value ->
                        { value with
                            historyRequest = Some(id, around)
                            reveal = around |> Option.orElse value.reveal })
                    state

            send target "history" (Request.create id RequestOperation.Recall fields) next

    let private finishHistory target id state =
        match state.conversations.TryFind target with
        | Some view when view.historyRequest |> Option.exists (fun (request, _) -> request = id) ->
            let wanted = view.desiredHistoryTarget

            let next =
                change
                    target
                    (fun value ->
                        { value with
                            historyRequest = None
                            desiredHistoryTarget = None })
                    state

            match wanted with
            | Some targetId -> history target None (Some targetId) next
            | None -> next, []
        | _ -> state, []

    let private currentHistory target id request state =
        match state.conversations.TryFind target, request with
        | Some view, Request.ReadHistory(_, read) ->
            view.historyRequest |> Option.exists (fun (active, _) -> active = id)
            && view.session = Some read.session
        | _ -> false

    let private item id kind label text source state =
        { id = id
          kind = kind
          label = label
          textContent = ClientText.ofString text
          source = source
          state = state
          call = None
          turn = None
          attempt = None
          record = None
          arguments = None
          parts = []
          availability = None
          partCount = None
          fullText = Map.empty
          contentSlices = Map.empty
          metadata = None }

    let private shellDisplayId (message: Message) =
        if
            message.context_only
            && message.id.StartsWith("shell-", StringComparison.Ordinal)
        then
            Some("shell:" + message.id.Substring("shell-".Length))
        else
            None

    let private copyFieldText (item: ClientItem) field (text: string) =
        if field <> "output" || item.kind = "shell" then
            Ok text
        else
            match item.metadata with
            | Some metadata when
                (ClientJson.field "output_offset" metadata).IsSome
                && (ClientJson.field "output_length" metadata).IsSome
                ->
                let offset = ClientJson.number "output_offset" metadata
                let length = ClientJson.number "output_length" metadata

                if
                    offset >= 0L
                    && length >= 0L
                    && offset <= int64 text.Length
                    && length <= int64 text.Length - offset
                then
                    Ok(text.Substring(int offset, int length))
                else
                    Error "The complete command output is unavailable."
            | _ -> Error "This record does not identify the command output separately."

    let private sharedShell (state: ClientState) (view: Conversation) (entry: ClientItem) =
        match state.shellInputs.TryFind entry.id with
        | Some displayId ->
            match view.items.TryFind displayId with
            | Some existing ->
                { existing with
                    source = entry.source
                    state = "complete"
                    label =
                        existing.label.Replace(" · sharing", " · shared").Replace(" · share unconfirmed", " · shared") }
            | None ->
                { entry with
                    id = displayId
                    kind = "shell"
                    label = "User shell · shared" }
        | None -> entry

    let private mergeItem (previous: ClientItem option) (entry: ClientItem) =
        match previous with
        | None -> entry
        | Some prior ->
            let stale =
                match prior.source, entry.source with
                | ClientItemSource.Record before, ClientItemSource.Record after -> before > after
                | ClientItemSource.Record _, _ -> true
                | ClientItemSource.Reply _, ClientItemSource.Local -> true
                | _ -> false

            if stale then
                prior
            else
                // Exact reads belong to a specific record, not to a display slot
                // that a newer tool Attempt can reuse.
                let sameRecord =
                    (prior.record.IsSome && prior.record = entry.record)
                    || prior.kind = "assistant"
                    || prior.kind = "reasoning"

                let samePosition =
                    prior.recordPosition.IsSome && prior.recordPosition = entry.recordPosition

                let entry =
                    if sameRecord then
                        { entry with
                            fullText = prior.fullText
                            contentSlices = prior.contentSlices
                            arguments = prior.fullText.TryFind "arguments" |> Option.orElse entry.arguments }
                    else
                        entry

                if sameRecord && prior.fullText.ContainsKey "text" then
                    { entry with
                        textContent = prior.textContent
                        availability = Some "exact" }
                elif
                    samePosition
                    && prior.state = "complete"
                    && (prior.availability = Some "exact"
                        || entry.availability.IsNone
                        || entry.availability = Some "chunked"
                        || entry.availability = Some "unavailable")
                then
                    prior
                elif
                    sameRecord
                    && prior.availability = Some "provisional"
                    && entry.availability = Some "chunked"
                then
                    { entry with
                        textContent = prior.textContent
                        availability = Some "provisional" }
                else
                    entry

    let private add target entry state =
        change
            target
            (fun view ->
                let entry = sharedShell state view entry
                ConversationItems.put (mergeItem (view.items.TryFind entry.id) entry) view)
            state

    let private decodeItem (value: JsonElement) =
        let entry = HistoryItem.ofJson value

        { id = entry.id
          kind = entry.kind
          label = entry.label
          textContent = entry.text |> Option.defaultValue "" |> ClientText.ofString
          source = ClientItemSource.Record entry.sequence
          state = entry.state |> Option.defaultValue ""
          call = entry.call |> Option.bind nonempty
          turn = entry.turn |> Option.bind nonempty
          attempt = entry.attempt |> Option.bind nonempty
          record = entry.record |> nonempty
          arguments = entry.arguments |> Option.bind nonempty
          parts = entry.parts
          availability = entry.availability |> nonempty
          partCount = Some(int64 entry.part_count)
          fullText = Map.empty
          contentSlices = Map.empty
          metadata = entry.metadata }

    let inputHistory shell state =
        let retained =
            (conversation state).items
            |> Map.toSeq
            |> Seq.map snd
            |> Seq.choose (fun item -> item.recordPosition |> Option.map (fun position -> position, item))
            |> Seq.sortByDescending fst
            |> Seq.map snd
            |> Seq.choose (fun item ->
                if shell then
                    item.metadata
                    |> Option.map (ClientJson.text "command")
                    |> Option.filter (String.IsNullOrWhiteSpace >> not)
                elif item.kind = "user" then
                    item.fullText.TryFind "text"
                    |> Option.orElseWith (fun () ->
                        if
                            item.availability = Some "chunked"
                            || item.availability = Some "unavailable"
                            || (item.parts |> List.exists (fun part -> part.kind <> "text"))
                        then
                            None
                        else
                            Some item.text)
                else
                    None)
            |> Seq.toList

        let local =
            match state.interaction.shellHistory.TryFind state.selected with
            | Some commands when shell -> commands
            | _ -> []

        local @ retained
        |> List.filter (String.IsNullOrEmpty >> not)
        |> List.distinct
        |> List.toArray

    let private inputNavigation direction state =
        let shell = (conversation state).shellMode
        let key = state.selected + (if shell then ":shell" else ":message")

        let editor =
            state.interaction.editors.TryFind key
            |> Option.defaultWith (fun () -> TextEditor())

        let navigation =
            match state.interaction.historyPositions.TryFind key with
            | Some(entries, index) when
                not editor.HasSelection
                && (if direction > 0 then
                        editor.Cursor = 0
                    else
                        editor.Cursor = editor.Length)
                && index >= 0
                && index < entries.Length
                && editor.Text = entries[index]
                ->
                Some(entries, index)
            | _ when direction > 0 && editor.Length = 0 && not editor.HasSelection -> Some(inputHistory shell state, -1)
            | _ -> None

        navigation
        |> Option.bind (fun (entries, index) ->
            if entries.Length = 0 then
                None
            else
                Some(key, entries, min (entries.Length - 1) (index + direction)))

    let canBrowseInput direction state =
        (inputNavigation direction state).IsSome

    let private updateEditor (key: string) (change: TextEditor -> TextEditor) (state: ClientState) =
        let current =
            state.interaction.editors.TryFind key
            |> Option.defaultWith (fun () -> TextEditor())

        let updated = change current

        if obj.ReferenceEquals(current, updated) then
            state
        else
            let completion =
                state.interaction.completions.TryFind key
                |> Option.defaultWith (fun () -> CommandCompletion())

            let textChanged = current.Text <> updated.Text

            { state with
                interaction =
                    { state.interaction with
                        editors = state.interaction.editors.Add(key, updated)
                        historyPositions =
                            if textChanged then
                                state.interaction.historyPositions.Remove key
                            else
                                state.interaction.historyPositions
                        completions =
                            if textChanged then
                                state.interaction.completions.Add(key, completion.TextChanged(updated.Text))
                            else
                                state.interaction.completions } }

    let private recoverMessage target (message: Message) admission (state: ClientState) =
        if message.context_only then
            state
        elif state.recoveredDrafts.ContainsKey message.id then
            { state with
                recoveredDrafts =
                    state.recoveredDrafts
                    |> Map.change message.id (Option.map (fun draft -> { draft with admission = admission })) }
        elif isRestored message.id state then
            state
        else
            let submitted = state.submittedDrafts.TryFind message.id

            let editor, clearedVersion =
                submitted
                |> Option.bind _.editor
                |> Option.defaultValue (TextEditor(message.text), -1L)

            let references = submitted |> Option.map _.references |> Option.defaultValue []

            let markRecovered state =
                { state with
                    submittedDrafts =
                        state.submittedDrafts
                        |> Map.change message.id (Option.map (fun draft -> { draft with recoveryPresented = true })) }

            let key = target + ":message"
            let current = state.interaction.editors.TryFind key

            let canRestore =
                (state.conversations.TryFind target
                 |> Option.exists (fun view -> view.references.IsEmpty))
                && (current
                    |> Option.exists (fun value ->
                        value.Version = clearedVersion && value.Text = "" && clearedVersion >= 0L))

            if canRestore then
                let interaction =
                    { state.interaction with
                        editors = state.interaction.editors.Add(key, editor) }

                let state =
                    change
                        target
                        (fun view ->
                            { view with
                                references = references @ view.references })
                        state

                { state with interaction = interaction } |> markRecovered
            else
                { state with
                    recoveredDrafts =
                        state.recoveredDrafts.Add(
                            message.id,
                            { target = target
                              text = message.text
                              references = references
                              editor = editor
                              admission = admission }
                        ) }
                |> markRecovered

    let private markRetainedAdmission id admission (drafts: Map<string, RetainedNewerDraft>) =
        drafts
        |> Map.change
            id
            (Option.map (fun retained ->
                { retained with
                    recovered =
                        { retained.recovered with
                            admission = admission } }))

    let private clearRenameDraft (target: string) (title: string) (state: ClientState) =
        let key = target + ":message"

        updateEditor
            key
            (fun editor ->
                let command = editor.Text.Trim()

                if
                    command.StartsWith("/rename ", StringComparison.Ordinal)
                    && command.Substring(8) = title
                then
                    editor.Replace ""
                else
                    editor)
            state

    let messageReason target (state: ClientState) =
        if not state.connected then
            Some "Disconnected; reconnect before sending."
        elif
            selectedSession { state with selected = target }
            |> Option.exists (fun session -> session.state = "ended")
        then
            Some "This Session has ended. Start a new conversation to send a message."
        else
            None

    let private beginMessage
        (target: string)
        (references: CapturedReference list)
        (id: string)
        (text: string)
        (contextOnly: bool)
        (capture: JsonElement option)
        (state: ClientState)
        =
        match state.conversations.TryFind target with
        | None ->
            { state with
                feedback = localFeedback "message" "The originating conversation is unavailable." state },
            []
        | Some _ when (messageReason target state).IsSome ->
            { state with
                feedback = localFeedback "message" (messageReason target state).Value state },
            []
        | Some _ when not contextOnly && hasPendingCapture target state ->
            { state with
                feedback =
                    localFeedback
                        "message"
                        ("Reference capture is still in progress. The draft has been kept; send after capture finishes.")
                        state },
            []
        | Some _ when String.IsNullOrWhiteSpace text && (contextOnly || references.IsEmpty) -> state, []
        | Some _ when
            int64 text.Length > ClientLimits.maxMessageUtf8Bytes
            || int64 (Encoding.UTF8.GetByteCount text) > ClientLimits.maxMessageUtf8Bytes
            ->
            { state with
                feedback =
                    localFeedback
                        "message"
                        (if contextOnly then
                             sprintf
                                 "Shell output exceeds the %d-byte message limit and remains local."
                                 ClientLimits.maxMessageUtf8Bytes
                         else
                             sprintf
                                 "Message exceeds the %d-byte UTF-8 limit. Shorten it or add a file reference; the draft and references were kept."
                                 ClientLimits.maxMessageUtf8Bytes)
                        state },
            []
        | Some _ when
            (state.pending
             |> Map.toSeq
             |> Seq.sumBy (fun (_, pending) ->
                 match pending.request with
                 | Request.Message _ -> 1
                 | _ -> 0))
            + (state.queued |> Map.toSeq |> Seq.sumBy (snd >> List.length))
            >= messageAdmissionLimit
            ->
            { state with
                feedback =
                    localFeedback
                        "message"
                        (if contextOnly then
                             "Too many messages are awaiting admission. Shell output remains local."
                         else
                             "Too many messages are awaiting admission. The draft has been kept; wait for receipts or resolve unconfirmed messages.")
                        state },
            []
        | Some view ->
            let creating =
                state.pending
                |> Map.exists (fun _ pending ->
                    pending.target = target
                    && match pending.request with
                       | Request.Message message -> message.session_id.IsNone
                       | _ -> false)

            let message =
                { id = id
                  session = if view.session.IsNone then Some target else None
                  session_id = view.session
                  text = text
                  workdir = if view.session.IsNone then Some view.workdir else None
                  attachments = []
                  captures = if contextOnly then [] else references |> List.map _.token
                  model =
                    if view.session.IsNone then
                        view.modelChoice.explicitValue
                    else
                        None
                  reasoning_effort =
                    if view.session.IsNone then
                        view.effortChoice.explicitValue
                    else
                        None
                  context_only = contextOnly
                  capture = capture }

            let label =
                if contextOnly then
                    "User shell · sharing"
                else
                    "You · sending"

            let next =
                match shellDisplayId message with
                | Some displayId ->
                    change
                        target
                        (fun conversation ->
                            { conversation with
                                items =
                                    conversation.items
                                    |> Map.change
                                        displayId
                                        (Option.map (fun entry ->
                                            { entry with
                                                label = entry.label + " · sharing"
                                                state = "sharing" })) })
                        state
                | None -> add target (item ("pending:" + id) "user" label text ClientItemSource.Local "sending") state

            let next, effects =
                if creating then
                    let waiting = next.queued.TryFind target |> Option.defaultValue []

                    { next with
                        queued = next.queued.Add(target, waiting @ [ message ]) },
                    []
                else
                    send target "message" (Request.Message message) next

            if contextOnly then
                next, effects
            else
                let captured = references |> List.map _.token |> Set.ofList

                let next =
                    if references.IsEmpty then
                        next
                    else
                        change
                            target
                            (fun view ->
                                { view with
                                    references =
                                        view.references |> List.filter (fun r -> not (captured.Contains r.token)) })
                            next

                { next with
                    submittedDrafts =
                        next.submittedDrafts.Add(
                            id,
                            { references = references
                              editor = None
                              recoveryPresented = false }
                        ) },
                effects

    let private reconcileFeedback event (before: ClientState) (next: ClientState) (effects: ClientEffect list) =
        let mutable feedback = next.feedback

        let report owner operation target text =
            feedback <- ClientFeedback.report owner operation target text feedback

        for effect in effects do
            match effect with
            | ClientEffect.Send request ->
                next.pending.TryFind(Request.id request)
                |> Option.iter (fun pending ->
                    let owner = requestOwner pending

                    match event with
                    | ClientEvent.Act _ when pending.target = next.selected ->
                        feedback <-
                            { feedback with
                                actionOwner = Some owner }
                    | _ -> ())
            | ClientEffect.SavePreferences _ ->
                feedback <-
                    { feedback with
                        actionOwner = Some "preferences" }
            | _ -> ()

        match event with
        | ClientEvent.PreferencesSaved(operation, result) when before.interaction.preferencesPending = Some operation ->
            match result with
            | Ok() -> feedback <- ClientFeedback.resolve "preferences" feedback
            | Error text -> report "preferences" operation None ("Interface preferences were not saved: " + text)
        | ClientEvent.Received(Notification.Problem problem) ->
            match problem.id |> Option.bind before.pending.TryFind with
            | Some pending ->
                let owner = requestOwner pending

                let applies =
                    if pending.operation = "configuration" then
                        currentDefaults pending before
                    elif pending.operation = "preview" || pending.operation = "git_diff" then
                        before.conversations.TryFind pending.target
                        |> Option.bind _.reader
                        |> Option.exists (fun reader -> reader.request = problem.id)
                    else
                        true

                if pending.current && applies then
                    report owner problem.id.Value (Some pending.target) problem.text
            | None when problem.id.IsNone -> report "server" (string (feedback.sequence + 1L)) None problem.text
            | None -> ()
        | ClientEvent.Act(ClientAction.ChangePreferences(_, false)) ->
            feedback <- ClientFeedback.resolve "preferences" feedback
        | _ -> ()

        // A new submission deliberately supersedes recovered delivery failures in
        // that draft. Unresolved operations in other drafts remain owned there.
        match event with
        | ClientEvent.Act(ClientAction.SubmitDraft _)
        | ClientEvent.Act(ClientAction.SendMessage _) when not effects.IsEmpty ->
            let target =
                match event with
                | ClientEvent.Act(ClientAction.SubmitDraft(_, target, _, _, _, _)) -> target
                | _ -> next.selected

            feedback <-
                { feedback with
                    conditions =
                        feedback.conditions
                        |> Map.filter (fun owner condition ->
                            not (
                                owner.StartsWith("message:", StringComparison.Ordinal)
                                && condition.target = Some target
                            )) }
        | _ -> ()

        match event with
        | ClientEvent.Received(Notification.Accepted(id, _, _, _)) ->
            before.pending.TryFind id
            |> Option.iter (fun pending ->
                let wasDraft =
                    before.conversations.TryFind pending.target
                    |> Option.exists (fun view -> view.session.IsNone)

                let hasSession =
                    next.conversations.TryFind pending.target
                    |> Option.exists (fun view -> view.session.IsSome)

                if wasDraft && hasSession then
                    feedback <- ClientFeedback.resolve (localOwner pending.target "rename") feedback)
        | _ -> ()

        feedback <-
            { feedback with
                actionOwner =
                    if before.selected <> next.selected then
                        None
                    else
                        feedback.actionOwner }

        let feedback, notice = ClientFeedback.select next.selected feedback

        { next with
            feedback = feedback
            notice = notice }

    let rec update event state =
        if not (accepts event state) then
            state, []
        else
            let input =
                match event with
                | ClientEvent.Received(Notification.Accepted(id, _, _, _))
                | ClientEvent.Received(Notification.Query(_, id, _)) ->
                    match state.pending.TryFind id with
                    | Some pending when pending.current ->
                        { state with
                            feedback = ClientFeedback.resolve (requestOwner pending) state.feedback }
                    | _ -> state
                | ClientEvent.Act action ->
                    match localAction action with
                    | Some owner ->
                        { state with
                            feedback = ClientFeedback.resolve (localOwner state.selected owner) state.feedback }
                    | None -> state
                | _ -> state

            let next, effects = updateCore event input

            let rec refresh current =
                match current.metadataRefresh with
                | target :: rest when current.connected && not (hasPendingMetadata None current) ->
                    let current = { current with metadataRefresh = rest }

                    match current.conversations.TryFind target |> Option.bind _.session with
                    | Some session -> requestSessionMetadata target session current
                    | None -> refresh current
                | _ -> current, []

            let next, refreshEffects = refresh next
            let effects = effects @ refreshEffects
            let next = reconcileFeedback event state next effects
            reconcilePanels state event next, effects

    and private updateCore event state =
        match event with
        | ClientEvent.Act action ->
            match action with
            | ClientAction.NewSession id ->
                let id, state =
                    if String.IsNullOrWhiteSpace id then
                        requestId state
                    else
                        id, state

                let next =
                    { state with
                        selected = id
                        pendingCopy = None
                        conversations = state.conversations.Add(id, draft state state.workdir)
                        workView = ClientWorkView.Conversation
                        panel = None
                        feedback = { state.feedback with transient = None } }

                update (ClientEvent.Act(queryConfiguration ())) next
            | ClientAction.SelectSession id ->
                let key = keyFor id state

                let next =
                    if state.conversations.ContainsKey key then
                        state
                    else
                        let snapshot = state.sessions.TryFind id

                        let view =
                            { draft state (snapshot |> Option.map _.binding.workdir |> Option.defaultValue "") with
                                session = Some id }

                        { state with
                            conversations = state.conversations.Add(key, view) }

                let next =
                    { next with
                        selected = key
                        pendingCopy = None
                        workView = ClientWorkView.Conversation
                        panel = None
                        feedback = { next.feedback with transient = None } }

                let next, historyEffects = history key None None next

                if
                    next.sessions.TryFind id
                    |> Option.exists (fun snapshot -> snapshot.state <> "ended")
                then
                    next, historyEffects
                else
                    let loading, metadataEffects =
                        update (ClientEvent.Act ClientAction.RefreshSelectedSessionMetadata) next

                    loading, historyEffects @ metadataEffects
            | ClientAction.RefreshSelectedSessionMetadata ->
                match (conversation state).session with
                | None -> state, []
                | Some session when
                    state.sessions.TryFind session
                    |> Option.exists (fun snapshot -> snapshot.state <> "ended")
                    ->
                    state, []
                | Some _ when not state.connected ->
                    { state with
                        feedback = localFeedback "session_metadata" "Reconnect to load Session metadata." state },
                    []
                | Some _ when hasPendingMetadata (Some state.selected) state -> state, []
                | Some session -> requestSessionMetadata state.selected session state
            | ClientAction.RefreshGitBranch ->
                let view = conversation state

                if
                    String.IsNullOrWhiteSpace view.workdir
                    || not (Path.IsPathFullyQualified view.workdir)
                then
                    state, []
                elif
                    view.gitBranchRequest
                    |> Option.exists (fun (_, directory, session) -> directory = view.workdir && session = view.session)
                then
                    state, []
                else
                    let id, next = requestId state

                    change
                        state.selected
                        (fun view ->
                            { view with
                                gitBranchRequest = Some(id, view.workdir, view.session) })
                        next,
                    [ ClientEffect.ReadGitBranch(state.selected, id, view.workdir) ]
            | ClientAction.VisitSession(session, destination) ->
                let selected, firstEffects =
                    update (ClientEvent.Act(ClientAction.SelectSession session)) state

                let arrived, nextEffects = update (ClientEvent.Act destination) selected
                arrived, firstEffects @ nextEffects
            | ClientAction.OpenPanel name ->
                let owner = state.selected + "\u0000" + (conversation state).workdir

                let browser =
                    state.panelModels.TryFind state.selected
                    |> Option.filter (fun model -> model.workspaceOwner = owner)

                let savedData = browser |> Option.bind (fun model -> model.browserData.TryFind name)

                let model =
                    state.panelModels.TryFind state.selected
                    |> Option.defaultValue TerminalPanelModel.empty

                let next =
                    { state with
                        panelModels =
                            state.panelModels.Add(
                                state.selected,
                                { model with
                                    directoryRequests = Map.empty
                                    gitStatusAppend = if name = "changes" then false else model.gitStatusAppend }
                            )
                        panel =
                            Some
                                { name = name
                                  request = None
                                  data = savedData
                                  notice = None } }

                let requested =
                    match name with
                    | "sessions" -> Some(ClientAction.QuerySessions(sessionQuery model))
                    | "model" -> Some(query (RequestOperation.Settings SettingsOperation.Get) "get" [] next)
                    | "files" ->
                        let model = browser |> Option.defaultValue TerminalPanelModel.empty

                        if
                            savedData
                            |> Option.exists (fun data -> ClientJson.field "hits" data |> Option.isSome)
                        then
                            Some(
                                query
                                    (RequestOperation.Workspace WorkspaceOperation.Search)
                                    "search"
                                    [ "path", ClientJson.value model.fileSearchDirectory
                                      "query", ClientJson.value model.fileSearch ]
                                    next
                            )
                        else
                            let root =
                                if model.directoryRoot = "" then
                                    "."
                                else
                                    model.directoryRoot

                            Some(
                                query
                                    (RequestOperation.Workspace WorkspaceOperation.List)
                                    "list"
                                    [ "path", ClientJson.value root ]
                                    next
                            )
                    | "changes" ->
                        Some(query (RequestOperation.Workspace WorkspaceOperation.GitStatus) "git_status" [] next)
                    | "tools" -> None
                    | _ -> None

                match requested with
                | Some action -> update (ClientEvent.Act action) next
                | None when name = "tools" -> update (ClientEvent.Act(ClientAction.RefreshCapabilities("", None))) next
                | None -> next, []
            | ClientAction.OpenAttention ->
                let model = panelModel state

                let prior =
                    model.attentionPrevious
                    |> Option.defaultValue (
                        model.sessionQuery,
                        model.directoryFilter,
                        model.stateFilter,
                        model.attentionOnly,
                        model.focusedSessionId,
                        model.listSelections.TryFind "sessions:list",
                        (if state.panel |> Option.exists (fun panel -> panel.name = "sessions") then
                             state.interaction.terminal.View.Scrolls.TryFind "sessions:list"
                         else
                             model.browserScrolls.TryFind "sessions")
                    )

                let model =
                    { model with
                        attentionOnly = true
                        attentionPrevious = Some prior
                        sessionQuery = ""
                        directoryFilter = ""
                        stateFilter = "" }

                let next =
                    { state with
                        panelModels = state.panelModels.Add(state.selected, model) }

                update (ClientEvent.Act(ClientAction.OpenPanel "sessions")) next
            | ClientAction.OpenCall callId ->
                let model =
                    { panelModel state with
                        selectedCall = callId }

                let next =
                    { state with
                        panelModels = state.panelModels.Add(state.selected, model) }

                let opened, effects = update (ClientEvent.Act(ClientAction.OpenPanel "call")) next

                if
                    opened.calls.ContainsKey callId
                    || (conversation opened).toolDetails.ContainsKey callId
                then
                    opened, effects
                elif (conversation opened).session.IsSome then
                    let loading, emitted =
                        update
                            (ClientEvent.Act(
                                query
                                    RequestOperation.Recall
                                    "detail"
                                    [ "view", ClientJson.value "conversation"; "record", ClientJson.value callId ]
                                    opened
                            ))
                            opened

                    loading, effects @ emitted
                else
                    opened, effects
            | ClientAction.OpenEvidence record ->
                let next, _ = update (ClientEvent.Act ClientAction.ShowConversation) state
                update (ClientEvent.Act(ClientAction.LoadHistory(None, Some record))) next
            | ClientAction.BrowseInput direction ->
                match inputNavigation direction state with
                | None -> state, []
                | Some(key, entries, index) ->
                    let next =
                        updateEditor key (fun editor -> editor.Replace(if index < 0 then "" else entries[index])) state

                    if index < 0 then
                        next, []
                    else
                        { next with
                            interaction =
                                { next.interaction with
                                    historyPositions = next.interaction.historyPositions.Add(key, (entries, index)) } },
                        []
            | ClientAction.SetEditor(key, editor) ->
                let next = updateEditor key (fun _ -> editor) state

                match next.interaction.referenceOrigin, next.panel with
                | Some(target, start), Some panel when
                    panel.name = "reference" && target = next.selected && key = target + ":message"
                    ->
                    if
                        editor.Cursor <= start
                        || start >= editor.Length
                        || editor.Text[start] <> '@'
                        || editor.Text.Substring(start, editor.Cursor - start)
                           |> Seq.exists Char.IsWhiteSpace
                    then
                        update
                            (ClientEvent.Act ClientAction.ClosePanel)
                            { next with
                                interaction =
                                    { next.interaction with
                                        referenceOrigin = None } }
                    else
                        let query = editor.Text.Substring(start + 1, editor.Cursor - start - 1)
                        let model = panelModel next

                        if model.referenceQuery = query then
                            next, []
                        else
                            { next with
                                panelModels = next.panelModels.Add(target, { model with referenceQuery = query }) },
                            [ ClientEffect.DelayReferenceSearch(target, key, editor.Version, query) ]
                | _ -> next, []
            | ClientAction.SearchReferences target ->
                if target <> state.selected then
                    state, []
                else
                    let model = panelModel state

                    let queryText =
                        if state.panel |> Option.exists (fun panel -> panel.name = "reference") then
                            model.referenceQuery
                        else
                            model.path

                    let owner = target + "\u0000" + (conversation state).workdir

                    let directory =
                        if model.workspaceOwner <> owner || model.directoryRoot = "" then
                            "."
                        else
                            model.directoryRoot

                    let next =
                        { state with
                            panelModels =
                                state.panelModels.Add(
                                    target,
                                    TerminalPanelModel.update
                                        (TerminalPanelAction.SetFileSearch(queryText, directory))
                                        model
                                ) }

                    update
                        (ClientEvent.Act(
                            query
                                (RequestOperation.Workspace WorkspaceOperation.Search)
                                "search"
                                [ "path", ClientJson.value directory; "query", ClientJson.value queryText ]
                                next
                        ))
                        next
            | ClientAction.SubmitComposer ->
                let view = conversation state
                let key = state.selected + (if view.shellMode then ":shell" else ":message")

                let editor =
                    state.interaction.editors.TryFind key
                    |> Option.defaultWith (fun () -> TextEditor())

                let text = editor.Text
                let dispatch action next = update (ClientEvent.Act action) next

                if text.EndsWith('\\') then
                    updateEditor key (fun value -> value.DeleteBackward().Insert "\n") state, []
                elif
                    String.IsNullOrWhiteSpace text
                    && view.references.IsEmpty
                    && not (hasPendingCapture state.selected state)
                then
                    state, []
                elif view.shellMode then
                    if view.shellRunning.IsSome then
                        state, []
                    else
                        let id, next = requestId state
                        let next, effects = dispatch (ClientAction.RunShell(id, text)) next

                        if next.conversations[state.selected].shellRunning = Some id then
                            updateEditor key (fun value -> value.Replace "") next, effects
                        else
                            next, effects
                else
                    match ClientCommands.parse text with
                    | Some action ->
                        let action, next =
                            match action with
                            | ClientAction.NewSession _ ->
                                let id, next = requestId state
                                ClientAction.NewSession id, next
                            | _ -> action, state

                        let next, effects = dispatch action next

                        match action with
                        | ClientAction.RenameSession _ -> next, effects
                        | _ -> updateEditor key (fun value -> value.Replace "") next, effects
                    | None when text.StartsWith('/') ->
                        dispatch
                            (ClientAction.Notice "Unknown command. Edit the command or remove / to send a message.")
                            state
                    | None ->
                        let id, next = requestId state

                        dispatch
                            (ClientAction.SubmitDraft(id, state.selected, key, text, editor.Version, view.references))
                            next
            | ClientAction.RefreshLayout -> state, []
            | ClientAction.SetReader(key, reader) ->
                { state with
                    interaction =
                        { state.interaction with
                            readers = state.interaction.readers.Add(key, reader) } },
                []
            | ClientAction.SetReaderLayouts readers ->
                { state with
                    interaction =
                        { state.interaction with
                            readers = readers } },
                []
            | ClientAction.SetPanelEditor(key, editor) ->
                { state with
                    interaction =
                        { state.interaction with
                            panelEditors = state.interaction.panelEditors.Add(key, editor) } },
                []
            | ClientAction.SetCompletion(key, completion) ->
                { state with
                    interaction =
                        { state.interaction with
                            completions = state.interaction.completions.Add(key, completion) } },
                []
            | ClientAction.LoadPreferences result ->
                let interaction =
                    match result with
                    | Ok preferences ->
                        { state.interaction with
                            preferences = preferences
                            preferencesNotice = None }
                    | Error problem ->
                        { state.interaction with
                            preferencesNotice = Some problem }

                { state with interaction = interaction }, []
            | ClientAction.EditPreferences draft ->
                { state with
                    interaction =
                        { state.interaction with
                            preferencesDraft = draft } },
                []
            | ClientAction.SelectPreferenceAction action ->
                { state with
                    interaction =
                        { state.interaction with
                            preferenceAction = action } },
                []
            | ClientAction.TerminalInteractionChanged terminal ->
                { state with
                    interaction =
                        { state.interaction with
                            terminal = terminal } },
                []
            | ClientAction.ReadingRegionChanged region ->
                if region = "reader" || region = "conversation" then
                    { state with
                        interaction =
                            { state.interaction with
                                lastReadingRegion = state.interaction.lastReadingRegion.Add(state.selected, region) } },
                    []
                else
                    state, []
            | ClientAction.RevealSearchResult id ->
                let reader =
                    state.interaction.readers.TryFind state.selected
                    |> Option.defaultWith (fun () -> TranscriptState())

                let returning =
                    state.panel
                    |> Option.map (fun panel -> state.selected, panel, reader.Bookmark(), (conversation state).expanded)

                let next =
                    { state with
                        interaction =
                            { state.interaction with
                                searchReturn = returning } }

                let next, effects = update (ClientEvent.Act ClientAction.ClosePanel) next

                let next, loading =
                    update (ClientEvent.Act(ClientAction.LoadHistory(None, Some id))) next

                next, effects @ loading
            | ClientAction.ReturnToSearch ->
                match state.interaction.searchReturn with
                | Some(target, panel, bookmark, _) when target = state.selected ->
                    let next, effects = update (ClientEvent.Act(ClientAction.RestorePanel panel)) state

                    let reader =
                        next.interaction.readers.TryFind target
                        |> Option.defaultWith (fun () -> TranscriptState())

                    { next with
                        interaction =
                            { next.interaction with
                                readers = next.interaction.readers.Add(target, reader.RestoreBookmark bookmark)
                                searchReturn = None } },
                    effects
                | _ -> state, []
            | ClientAction.InsertComposerText part ->
                let view = conversation state
                let key = state.selected + (if view.shellMode then ":shell" else ":message")

                let editor =
                    state.interaction.editors.TryFind key
                    |> Option.defaultWith (fun () -> TextEditor())

                let position = editor.Cursor
                let before = editor.Text.Substring(0, position)

                let canComplete =
                    not editor.HasSelection
                    && not view.shellMode
                    && (position = 0 || Char.IsWhiteSpace before[before.Length - 1])
                    && before.Split("```").Length % 2 = 1
                    && before.Split('`').Length % 2 = 1

                if part = "!" && position = 0 && not view.shellMode then
                    update (ClientEvent.Act(ClientAction.SetShellMode true)) state
                else
                    let next, effects =
                        update (ClientEvent.Act(ClientAction.SetEditor(key, editor.Insert part))) state

                    if part = "@" && canComplete then
                        let model = panelModel next

                        let next =
                            { next with
                                interaction =
                                    { next.interaction with
                                        referenceOrigin = Some(next.selected, position) }
                                panelModels = next.panelModels.Add(next.selected, { model with referenceQuery = "" }) }

                        let next, opening =
                            update (ClientEvent.Act(ClientAction.OpenPanel "reference")) next

                        next, effects @ opening
                    else
                        next, effects
            | ClientAction.ResolveCall(call, result) ->
                let blocked =
                    match state.calls.TryFind call with
                    | Some current -> current.state = "blocked"
                    | None ->
                        selectedSession state
                        |> Option.exists (fun session -> List.contains call session.blocked_calls)

                let evidence =
                    match result with
                    | Resolution.Retry value
                    | Resolution.Returned value
                    | Resolution.Failed value -> value
                    | Resolution.Check check -> check.details

                if not blocked then
                    update
                        (ClientEvent.Act(
                            ClientAction.Notice "This Call is no longer blocked. Review its current state."
                        ))
                        state
                elif String.IsNullOrWhiteSpace evidence then
                    update
                        (ClientEvent.Act(
                            ClientAction.Notice "Enter evidence or returned content before resolving the Call."
                        ))
                        state
                else
                    let id, next = requestId state
                    sendRequest "resolve" (Request.Control(id, ControlRequest.Resolve(call, result))) next
            | ClientAction.UpdatePanel(target, action) ->
                let model =
                    state.panelModels.TryFind target |> Option.defaultValue TerminalPanelModel.empty

                { state with
                    panelModels = state.panelModels.Add(target, TerminalPanelModel.update action model) },
                []
            | ClientAction.ClosePanel ->
                let model = panelModel state

                let model =
                    match state.panel, model.attentionPrevious with
                    | Some panel, Some(query, directory, stateFilter, attention, focused, selected, scroll) when
                        panel.name = "sessions"
                        ->
                        { model with
                            sessionQuery = query
                            directoryFilter = directory
                            stateFilter = stateFilter
                            attentionOnly = attention
                            focusedSessionId = focused
                            listSelections =
                                match selected with
                                | Some id -> model.listSelections.Add("sessions:list", id)
                                | None -> model.listSelections.Remove "sessions:list"
                            browserScrolls =
                                match scroll with
                                | Some offset -> model.browserScrolls.Add("sessions", offset)
                                | None -> model.browserScrolls.Remove "sessions"
                            attentionPrevious = None }
                    | _ -> model

                let closed =
                    { state with
                        panel = None
                        interaction =
                            { state.interaction with
                                referenceOrigin = None }
                        panelModels =
                            state.panelModels.Add(
                                state.selected,
                                { model with
                                    directoryRequests = Map.empty }
                            ) }

                let returnOwner =
                    state.interaction.panelReturn |> Option.map (fun (owner, _, _) -> owner)

                match returnOwner with
                | Some owner when owner <> state.selected ->
                    update (ClientEvent.Act(ClientAction.SelectSession owner)) closed
                | _ -> closed, []
            | ClientAction.RestorePanel saved ->
                let state =
                    match state.interaction.searchReturn with
                    | Some(target, panel, _, expanded) when target = state.selected && panel.name = saved.name ->
                        change target (fun view -> { view with expanded = expanded }) state
                    | _ -> state

                let browser = saved.name = "files" || saved.name = "changes"
                let owner = state.selected + "\u0000" + (conversation state).workdir

                let browserData =
                    if browser then
                        state.panelModels.TryFind state.selected
                        |> Option.filter (fun model -> model.workspaceOwner = owner)
                        |> Option.bind (fun model -> model.browserData.TryFind saved.name)
                    else
                        None

                { state with
                    panelModels =
                        state.panelModels.Add(
                            state.selected,
                            { (panelModel state) with
                                directoryRequests = Map.empty }
                        )
                    panel =
                        Some
                            { saved with
                                request = None
                                data = if browser then browserData else saved.data } },
                []
            | ClientAction.OpenWorkspace ->
                let next =
                    { state with
                        workView = ClientWorkView.Conversation
                        panel = None }

                if (conversation next).reader.IsSome then
                    change next.selected (fun view -> { view with readerVisible = true }) next, []
                else
                    update (ClientEvent.Act(ClientAction.OpenPanel "files")) next
            | ClientAction.InspectReference token ->
                match
                    (conversation state).references
                    |> List.tryFind (fun reference -> reference.token = token)
                with
                | None ->
                    { state with
                        feedback = localFeedback "references" "Reference is no longer available." state },
                    []
                | Some reference ->
                    let next =
                        { state with
                            workView = ClientWorkView.Conversation
                            panel = None }

                    change
                        next.selected
                        (fun view ->
                            { view with
                                readerVisible = true
                                reader =
                                    Some
                                        { kind = "reference"
                                          path = reference.label
                                          request = None
                                          data = Some reference.source
                                          notice = None } })
                        next,
                    []
            | ClientAction.CloseReader ->
                change state.selected (fun view -> { view with readerVisible = false }) state, []
            | ClientAction.ShowConversation ->
                let next =
                    { state with
                        workView = ClientWorkView.Conversation
                        panel = None }

                change next.selected (fun view -> { view with readerVisible = false }) next, []
            | ClientAction.CloseSettings ->
                { state with
                    workView = ClientWorkView.Conversation
                    panel = None },
                []
            | ClientAction.OpenSettings ->
                let next =
                    { state with
                        workView = ClientWorkView.Settings
                        panel = None
                        settings = { state.settings with notice = None } }

                update (ClientEvent.Act(query (RequestOperation.Settings SettingsOperation.Get) "get" [] next)) next
            | ClientAction.SendMessage(id, text) ->
                beginMessage state.selected (conversation state).references id text false None state
            | ClientAction.SubmitDraft(id, target, editorKey, text, editorVersion, references) ->
                let next, effects = beginMessage target references id text false None state

                let accepted =
                    next.pending.ContainsKey id
                    || (next.queued.TryFind target
                        |> Option.exists (List.exists (fun message -> message.id = id)))

                if accepted then
                    let editor =
                        state.interaction.editors.TryFind editorKey
                        |> Option.defaultWith (fun () -> TextEditor())

                    let next, submittedEditor =
                        if editor.Version = editorVersion && editor.Text = text then
                            let cleared = updateEditor editorKey (fun current -> current.Replace "") next
                            cleared, (editor, cleared.interaction.editors[editorKey].Version)
                        else
                            next, (TextEditor(text), -1L)

                    { next with
                        submittedDrafts =
                            next.submittedDrafts
                            |> Map.change
                                id
                                (Option.map (fun draft ->
                                    { draft with
                                        editor = Some submittedEditor })) },
                    effects
                else
                    next, effects
            | ClientAction.RetryPending id ->
                match state.pending.TryFind id with
                | Some pending when state.connected ->
                    match pending.request with
                    | Request.Message _ -> state, [ ClientEffect.Send pending.request ]
                    | _ -> state, []
                | _ ->
                    { state with
                        feedback =
                            if state.connected then
                                localFeedback "retry" "No unconfirmed message is available to retry." state
                            else
                                ClientFeedback.report
                                    "connection"
                                    (string (state.feedback.sequence + 1L))
                                    None
                                    "Reconnect before retrying admission. The request has not been resent."
                                    state.feedback },
                    []
            | ClientAction.RestoreRecovered id ->
                match state.recoveredDrafts.TryFind id with
                | None ->
                    { state with
                        feedback = localFeedback "recovery" "Recovered message is unavailable." state },
                    []
                | Some recovered when recovered.admission = "accepted" ->
                    { state with
                        feedback =
                            ClientFeedback.progress
                                ("Admission was confirmed. The message is already in the Session history.")
                                state.feedback },
                    []
                | Some recovered ->
                    let key = recovered.target + ":message"

                    match state.conversations.TryFind recovered.target with
                    | None ->
                        { state with
                            feedback = localFeedback "recovery" "The originating conversation is unavailable." state },
                        []
                    | Some _ when
                        state.retainedNewerDrafts
                        |> Map.exists (fun _ retained -> retained.recovered.target = recovered.target)
                        ->
                        { state with
                            feedback =
                                localFeedback
                                    "recovery"
                                    ("Return the retained newer draft before restoring another message.")
                                    state },
                        []
                    | Some view ->
                        let newer =
                            { recovered = recovered
                              editor = state.interaction.editors.TryFind key |> Option.defaultValue (TextEditor())
                              references = view.references }

                        let state =
                            change
                                recovered.target
                                (fun view ->
                                    { view with
                                        references = recovered.references })
                                state

                        { state with
                            interaction =
                                { state.interaction with
                                    editors = state.interaction.editors.Add(key, recovered.editor) }
                            recoveredDrafts = state.recoveredDrafts.Remove id
                            retainedNewerDrafts = state.retainedNewerDrafts.Add(id, newer)
                            feedback =
                                ClientFeedback.progress
                                    ("Recovered message restored. The newer draft can be returned.")
                                    state.feedback },
                        []
            | ClientAction.ReturnNewerDraft id ->
                match state.retainedNewerDrafts.TryFind id with
                | None ->
                    { state with
                        feedback = localFeedback "recovery" "The newer draft is unavailable." state },
                    []
                | Some retained ->
                    let key = retained.recovered.target + ":message"

                    match state.conversations.TryFind retained.recovered.target with
                    | None ->
                        { state with
                            feedback = localFeedback "recovery" "The originating conversation is unavailable." state },
                        []
                    | Some view ->
                        let current =
                            state.interaction.editors.TryFind key |> Option.defaultValue (TextEditor())

                        let recovered =
                            { retained.recovered with
                                text = current.Text
                                editor = current
                                references = view.references }

                        let next =
                            change
                                retained.recovered.target
                                (fun value ->
                                    { value with
                                        references = retained.references })
                                state

                        { next with
                            interaction =
                                { next.interaction with
                                    editors = next.interaction.editors.Add(key, retained.editor) }
                            recoveredDrafts = next.recoveredDrafts.Add(id, recovered)
                            retainedNewerDrafts = next.retainedNewerDrafts.Remove id
                            feedback =
                                ClientFeedback.progress
                                    ("Newer draft returned. The recovered message remains available.")
                                    next.feedback },
                        []
            | ClientAction.CopyRecovered id ->
                match state.recoveredDrafts.TryFind id with
                | Some recovered -> state, [ ClientEffect.Copy recovered.text ]
                | None ->
                    { state with
                        feedback = localFeedback "recovery" "Recovered message is unavailable." state },
                    []
            | ClientAction.RefreshCapabilities(queryText, cursor) ->
                match (conversation state).session with
                | None ->
                    let view =
                        { query = queryText
                          entries = []
                          cursor = None
                          version = ""
                          sessionId = ""
                          status = "unavailable"
                          notice = Some "Send a message to create a Session before inspecting its capabilities." }

                    { state with
                        capabilities = state.capabilities.Add(state.selected, view) },
                    []
                | Some session ->
                    let previous = state.capabilities.TryFind state.selected

                    if
                        cursor.IsSome
                        && (previous
                            |> Option.exists (fun view ->
                                view.sessionId <> session
                                || view.query <> queryText
                                || view.cursor <> cursor
                                || view.status <> "ready"))
                    then
                        { state with
                            feedback = localFeedback "capabilities" "Capabilities changed. Refresh the list." state },
                        []
                    else
                        let view =
                            { query = queryText
                              entries =
                                if cursor.IsSome then
                                    previous |> Option.map _.entries |> Option.defaultValue []
                                else
                                    []
                              cursor = cursor
                              version =
                                if cursor.IsSome then
                                    previous |> Option.map _.version |> Option.defaultValue ""
                                else
                                    ""
                              sessionId = session
                              status = "loading"
                              notice = None }

                        let next =
                            { state with
                                capabilities = state.capabilities.Add(state.selected, view) }

                        update
                            (ClientEvent.Act(
                                ClientAction.CreateRequest(
                                    (RequestOperation.Settings SettingsOperation.Capabilities),
                                    "capabilities",
                                    [ "session_id", ClientJson.value session
                                      "query", ClientJson.value queryText
                                      "page_size", ClientJson.integer 30L
                                      if cursor.IsSome then
                                          "cursor", ClientJson.value cursor.Value ]
                                )
                            ))
                            next
            | ClientAction.BeginGoalEdit ->
                match selectedSession state with
                | None ->
                    { state with
                        feedback = localFeedback "goal" "Send a message before setting a goal." state },
                    []
                | Some session when session.parent.IsSome ->
                    { state with
                        feedback = localFeedback "goal" "Child assignments are changed from their parent Session." state },
                    []
                | Some session ->
                    let model = panelModel state
                    let goal = session.goal

                    let fields =
                        model.fieldDrafts
                            .Add(
                                (state.selected, "goal", "", "Objective"),
                                goal |> Option.map _.objective |> Option.defaultValue ""
                            )
                            .Add(
                                (state.selected, "goal", "", "Requirements"),
                                goal
                                |> Option.map (fun g -> String.concat "\n" g.requirements)
                                |> Option.defaultValue ""
                            )
                            .Add(
                                (state.selected, "goal", "", "Deadline"),
                                goal |> Option.bind _.deadline |> Option.defaultValue ""
                            )

                    let model =
                        { model with
                            fieldDrafts = fields
                            goalEdit = GoalEdit.Editing(goal |> Option.map _.revision) }

                    { state with
                        panelModels = state.panelModels.Add(state.selected, model) },
                    []
            | ClientAction.ReviewGoalEdit ->
                match selectedSession state with
                | Some session ->
                    let model = panelModel state
                    let revision = session.goal |> Option.map _.revision

                    if model.goalEdit.isEditing && model.goalEdit.baseRevision <> revision then
                        let model =
                            { model with
                                goalEdit = GoalEdit.Editing revision }

                        { state with
                            panelModels = state.panelModels.Add(state.selected, model)
                            feedback =
                                ClientFeedback.progress
                                    ("Current goal reviewed. Apply will send your complete draft.")
                                    state.feedback },
                        []
                    else
                        state, []
                | None -> state, []
            | ClientAction.ApplyGoalEdit ->
                match selectedSession state with
                | None ->
                    { state with
                        feedback = localFeedback "goal" "This Session is unavailable." state },
                    []
                | Some session when session.parent.IsSome ->
                    { state with
                        feedback = localFeedback "goal" "Child assignments are changed from their parent Session." state },
                    []
                | Some session ->
                    let model = panelModel state
                    let currentRevision = session.goal |> Option.map _.revision

                    if not model.goalEdit.isEditing then
                        { state with
                            feedback = localFeedback "goal" "Open Edit goal before applying changes." state },
                        []
                    elif currentRevision <> model.goalEdit.baseRevision then
                        { state with
                            feedback =
                                localFeedback
                                    "goal"
                                    ("Goal changed in another client. Review the current definition before applying this draft.")
                                    state },
                        []
                    else
                        let field name =
                            model.fieldDrafts.TryFind(state.selected, "goal", "", name)
                            |> Option.defaultValue ""

                        let objective = (field "Objective").Trim()

                        let requirements =
                            (field "Requirements").Split([| '\n' |], StringSplitOptions.RemoveEmptyEntries)
                            |> Array.map _.Trim()
                            |> Array.filter ((<>) "")
                            |> Array.toList

                        let deadline = (field "Deadline").Trim()

                        if objective = "" then
                            { state with
                                feedback = localFeedback "goal" "Enter a goal objective." state },
                            []
                        else
                            let parsedDeadline =
                                if deadline = "" then
                                    Some None
                                else
                                    match
                                        DateTimeOffset.TryParseExact(
                                            deadline,
                                            [| "yyyy-MM-dd'T'HH:mm:ss'Z'"
                                               "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'"
                                               "yyyy-MM-dd'T'HH:mm:sszzz"
                                               "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz"
                                               "yyyy-MM-dd'T'HH:mm'Z'"
                                               "yyyy-MM-dd'T'HH:mmzzz" |],
                                            Globalization.CultureInfo.InvariantCulture,
                                            Globalization.DateTimeStyles.AssumeUniversal
                                            ||| Globalization.DateTimeStyles.AdjustToUniversal
                                        )
                                    with
                                    | true, value ->
                                        Some(
                                            Some(
                                                value.ToString(
                                                    "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'",
                                                    Globalization.CultureInfo.InvariantCulture
                                                )
                                            )
                                        )
                                    | _ -> None

                            match parsedDeadline with
                            | None ->
                                { state with
                                    feedback = localFeedback "goal" "Enter a valid deadline with a time zone." state },
                                []
                            | Some utc ->
                                let id, next = requestId state

                                let request =
                                    { session = session.session
                                      expected_revision = model.goalEdit.baseRevision |> Option.defaultValue 0L
                                      definition =
                                        Some
                                            { objective = objective
                                              requirements = requirements
                                              deadline = utc } }

                                send state.selected "goal" (Request.Control(id, ControlRequest.Goal request)) next
            | ClientAction.QuerySessions query ->
                let id, next = requestId state
                sendRequest "sessions" (Request.Sessions(id, query)) next
            | ClientAction.CreateRequest(requestOperation, operation, fields) ->
                let id, next = requestId state

                let fields =
                    if operation = "configuration" && (conversation state).session.IsNone then
                        fields @ [ "workdir", ClientJson.value (conversation state).workdir ]
                    else
                        fields

                let request = Request.create id requestOperation fields

                update (ClientEvent.Act(ClientAction.SendRequest(operation, request))) next
            | ClientAction.SendRequest(operation, request) -> sendRequest operation request state
            | ClientAction.RenameSession title -> rename title state
            | ClientAction.LoadHistory(cursor, around) ->
                let view = conversation state

                match around, view.historyRequest with
                | Some target, Some(_, activeAround) when view.session.IsSome && state.connected ->
                    change
                        state.selected
                        (fun value ->
                            { value with
                                desiredHistoryTarget = if activeAround = Some target then None else Some target
                                reveal = if activeAround = Some target then Some target else None })
                        state,
                    []
                | _ -> history state.selected cursor around state
            | ClientAction.LoadRecordText(displayId, field) ->
                let view = conversation state

                match tryItem displayId view with
                | None -> state, []
                | Some item when item.fullText.ContainsKey field -> state, []
                | Some item ->
                    let record = item.record |> Option.defaultValue displayId

                    let offset =
                        state.recordProgress.TryFind(state.selected, displayId, record, field)
                        |> Option.map fst
                        |> Option.defaultValue 0L

                    loadRecordText state.selected displayId record field offset state
            | ClientAction.LoadContentPart(displayId, index) ->
                let view = conversation state

                match tryItem displayId view with
                | Some item when index >= 0 && index < item.parts.Length ->
                    let part = item.parts[index]
                    let digest = part.digest |> Option.defaultValue ""
                    let record = item.record |> Option.defaultValue displayId

                    let alreadyLoading =
                        state.pending
                        |> Map.exists (fun _ pending ->
                            pending.target = state.selected
                            && (pending.contentRead
                                |> Option.exists (fun read ->
                                    read.entry = displayId && read.record = record && read.part = index)))

                    if alreadyLoading then
                        state, []
                    elif digest = "" then
                        { state with
                            feedback = localFeedback "content_bytes" "This part has no retained content digest." state },
                        []
                    else
                        let offset =
                            item.contentSlices.TryFind index
                            |> Option.map (ClientJson.number "range_end")
                            |> Option.defaultValue 0L

                        match item.contentSlices.TryFind index with
                        | Some slice when ClientJson.flag "complete" slice -> state, []
                        | _ -> loadContentPart state.selected displayId record index digest offset state
                | _ -> state, []
            | ClientAction.ClearReveal id ->
                change
                    state.selected
                    (fun v ->
                        { v with
                            reveal = if v.reveal = Some id then None else v.reveal
                            desiredHistoryTarget =
                                if v.desiredHistoryTarget = Some id then
                                    None
                                else
                                    v.desiredHistoryTarget })
                    state,
                []
            | ClientAction.ToggleDetails id ->
                let next =
                    change
                        state.selected
                        (fun v ->
                            { v with
                                expanded =
                                    if v.expanded.Contains id then
                                        v.expanded.Remove id
                                    else
                                        v.expanded.Add id })
                        state

                let view = conversation next

                match view.items.TryFind id with
                | Some value when view.expanded.Contains id && value.kind = "tool" && value.call.IsSome ->
                    update
                        (ClientEvent.Act(
                            query
                                RequestOperation.Recall
                                "detail"
                                [ "view", ClientJson.value "conversation"
                                  "record", ClientJson.value value.call.Value ]
                                next
                        ))
                        next
                | Some value when view.expanded.Contains id && value.availability = Some "chunked" ->
                    update (ClientEvent.Act(ClientAction.LoadRecordText(id, "text"))) next
                | _ -> next, []
            | ClientAction.SetBinding(workdir, model, effort) ->
                let view = conversation state

                if view.session.IsNone then
                    let directoryChanged = workdir |> Option.exists ((<>) view.workdir)

                    let choose (current: BindingChoice) selection =
                        let current =
                            if directoryChanged then
                                current.withDefault None
                            else
                                current

                        current.choose selection

                    let next =
                        change
                            state.selected
                            (fun v ->
                                { v with
                                    workdir = defaultArg workdir v.workdir
                                    modelChoice = choose v.modelChoice model
                                    effortChoice = choose v.effortChoice effort })
                            state

                    if directoryChanged then
                        update (ClientEvent.Act(queryConfiguration ())) next
                    else
                        next, []
                else
                    let fields =
                        (workdir
                         |> Option.map (fun x -> [ "workdir", ClientJson.value x ])
                         |> Option.defaultValue [])
                        @ (model
                           |> Option.map (fun x -> [ "model", ClientJson.value x ])
                           |> Option.defaultValue [])
                        @ (effort
                           |> Option.map (fun value -> [ "reasoning_effort", ClientJson.value value ])
                           |> Option.defaultValue [])

                    if fields.IsEmpty then
                        state, []
                    else
                        update
                            (ClientEvent.Act(control (RequestOperation.Control ControlOperation.Bind) fields state))
                            state
            | ClientAction.ClearEffort ->
                if (conversation state).session.IsNone then
                    let next =
                        change
                            state.selected
                            (fun v ->
                                { v with
                                    effortChoice = BindingChoice.Inherited((draft state v.workdir).effort) })
                            state

                    update (ClientEvent.Act(queryConfiguration ())) next
                else
                    update
                        (ClientEvent.Act(
                            control
                                (RequestOperation.Control ControlOperation.Bind)
                                [ "reasoning_effort", JsonSerializer.SerializeToElement null ]
                                state
                        ))
                        state
            | ClientAction.SetShellMode enabled ->
                change state.selected (fun v -> { v with shellMode = enabled }) state, []
            | ClientAction.SetShellSharing enabled ->
                change state.selected (fun v -> { v with shareShell = enabled }) state, []
            | ClientAction.RunShell(id, command) ->
                let view = conversation state

                if view.session.IsSome && (selectedSession state).IsNone then
                    { state with
                        feedback =
                            localFeedback
                                "shell"
                                ("Session metadata is unavailable. Refresh it before running a local command.")
                                state },
                    []
                elif view.shellRunning.IsSome then
                    { state with
                        feedback = localFeedback "shell" "A user command is already running in this conversation." state },
                    []
                elif String.IsNullOrWhiteSpace command then
                    state, []
                else
                    let next =
                        change
                            state.selected
                            (fun v ->
                                { v with
                                    shellMode = true
                                    shellRunning = Some id
                                    shellPending = false })
                            state
                        |> add
                            state.selected
                            { item
                                  ("shell:" + id)
                                  "shell"
                                  ("User shell · " + command)
                                  ""
                                  ClientItemSource.Local
                                  "running" with
                                metadata =
                                    Some(
                                        JsonSerializer.SerializeToElement
                                            {| command = command
                                               directory = view.workdir
                                               host = state.machineName
                                               share = view.shareShell |}
                                    ) }

                    let previous =
                        next.interaction.shellHistory.TryFind state.selected |> Option.defaultValue []

                    { next with
                        interaction =
                            { next.interaction with
                                shellHistory =
                                    next.interaction.shellHistory.Add(
                                        state.selected,
                                        command :: (previous |> List.filter ((<>) command))
                                    ) } },
                    [ ClientEffect.RunShell(state.selected, id, view.workdir, command, view.shareShell) ]
            | ClientAction.Interrupt ->
                let view = conversation state

                if view.shellMode then
                    match view.shellRunning with
                    | Some id when not view.shellPending ->
                        change state.selected (fun v -> { v with shellPending = true }) state,
                        [ ClientEffect.InterruptShell id ]
                    | _ -> state, []
                elif hasPendingCancel state.selected state then
                    state, []
                else
                    update (ClientEvent.Act(control (RequestOperation.Control ControlOperation.Cancel) [] state)) state
            | ClientAction.RemoveReference token ->
                change
                    state.selected
                    (fun v ->
                        { v with
                            references = v.references |> List.filter (fun r -> r.token <> token) })
                    state,
                []
            | ClientAction.CopySelection key ->
                match state.interaction.readers.TryFind key with
                | Some reader when reader.SelectedText <> "" ->
                    { state with pendingCopy = None }, [ ClientEffect.CopySelection(key, reader) ]
                | _ -> state, []
            | ClientAction.CopyLatest ->
                let latest =
                    ConversationItems.ordered (conversation state)
                    |> List.tryFindBack (fun i -> i.kind = "assistant" && i.state = "complete")

                match latest with
                | Some reply -> update (ClientEvent.Act(ClientAction.CopyItem(reply.id, "text"))) state
                | None ->
                    { state with
                        pendingCopy = None
                        feedback = localFeedback "copy" "No completed reply is available to copy." state },
                    []
            | ClientAction.CopyItem(displayId, field) ->
                let item = tryItem displayId (conversation state)
                let sourceField = copySourceField field

                let content =
                    item
                    |> Option.bind (fun value ->
                        value.fullText.TryFind sourceField
                        |> Option.orElseWith (fun () ->
                            if
                                value.availability = Some "chunked"
                                || value.availability = Some "provisional"
                                || value.availability = Some "unavailable"
                                || (sourceField = "text"
                                    && (value.parts |> List.exists (fun part -> part.kind <> "text")))
                            then
                                None
                            elif sourceField = "text" then
                                Some value.text
                            elif sourceField = "arguments" then
                                value.arguments
                            else
                                None))

                match content, item with
                | Some text, Some source ->
                    match copyFieldText source field text with
                    | Ok copied -> { state with pendingCopy = None }, [ ClientEffect.Copy copied ]
                    | Error problem ->
                        { state with
                            pendingCopy = None
                            feedback = localFeedback "copy" problem state },
                        []
                | None, Some item when item.availability <> Some "unavailable" && state.connected ->
                    let loading =
                        { state with
                            pendingCopy =
                                Some(state.selected, displayId, item.record |> Option.defaultValue displayId, field)
                            feedback = ClientFeedback.progress "Loading text to copy…" state.feedback }

                    update (ClientEvent.Act(ClientAction.LoadRecordText(displayId, sourceField))) loading
                | _ ->
                    { state with
                        pendingCopy = None
                        feedback =
                            localFeedback
                                "copy"
                                (if state.connected then
                                     "Full text is unavailable."
                                 else
                                     "Disconnected; reconnect before copying retained text.")
                                state },
                    []
            | ClientAction.Copy text -> { state with pendingCopy = None }, [ ClientEffect.Copy text ]
            | ClientAction.Notice text ->
                { state with
                    feedback = localFeedback "notice" text state },
                []
            | ClientAction.Progress text ->
                { state with
                    feedback = ClientFeedback.progress text state.feedback },
                []
            | ClientAction.DismissNotice ->
                { state with
                    feedback = ClientFeedback.dismiss state.feedback },
                []
            | ClientAction.ChangePreferences(value, persist) ->
                match ClientPreferences.validate value with
                | Error problem ->
                    { state with
                        interaction =
                            { state.interaction with
                                preferencesNotice = Some problem } },
                    []
                | Ok value ->
                    let operation, next = requestId state

                    { next with
                        interaction =
                            { next.interaction with
                                preferences = value
                                preferencesDraft = None
                                preferencesPending = if persist then Some operation else None
                                preferencesNotice =
                                    Some(
                                        if persist then
                                            "Saving interface preferences…"
                                        else
                                            "Applied for this client."
                                    ) } },
                    (if persist then
                         [ ClientEffect.SavePreferences(operation, value) ]
                     else
                         [])
            | ClientAction.Quit -> state, [ ClientEffect.Quit ]
        | ClientEvent.ReferenceSearchDue(target, key, version, queryText) ->
            let model = panelModel state

            if
                target = state.selected
                && state.panel |> Option.exists (fun panel -> panel.name = "reference")
                && state.interaction.referenceOrigin
                   |> Option.exists (fun (owner, _) -> owner = target)
                && state.interaction.editors.TryFind key
                   |> Option.exists (fun editor -> editor.Version = version)
                && model.referenceQuery = queryText
                && not (
                    model.fileSearch = queryText
                    && (state.panel |> Option.exists (fun panel -> panel.request.IsSome)
                        || model.fileSearchResult |> Option.exists (fun (query, _) -> query = queryText))
                )
            then
                update (ClientEvent.Act(ClientAction.SearchReferences target)) state
            else
                state, []
        | ClientEvent.SelectionCopied(key, snapshot) ->
            { state with
                interaction =
                    { state.interaction with
                        readers =
                            state.interaction.readers
                            |> Map.change key (Option.map (fun reader -> reader.ClearCopiedSelection snapshot)) } },
            []
        | ClientEvent.PreferencesSaved(operation, result) ->
            if state.interaction.preferencesPending <> Some operation then
                state, []
            else
                { state with
                    interaction =
                        { state.interaction with
                            preferencesPending = None
                            preferencesNotice =
                                Some(
                                    match result with
                                    | Ok() -> "Saved interface preferences."
                                    | Error text -> "Applied for this client; save failed: " + text
                                ) } },
                []
        | ClientEvent.GitBranchRead(target, id, directory, branch) ->
            match state.conversations.TryFind target with
            | Some view when
                view.gitBranchRequest = Some(id, directory, view.session)
                && view.workdir = directory
                ->
                change
                    target
                    (fun view ->
                        { view with
                            gitBranchCache = Some(directory, view.session, branch)
                            gitBranchRequest = None })
                    state,
                []
            | _ -> state, []
        | ClientEvent.Disconnected reason ->
            if not state.connected then
                state, []
            else
                let pendingMessages =
                    state.messageOrder
                    |> List.choose (fun id ->
                        state.pending.TryFind id
                        |> Option.bind (fun pending ->
                            match pending.request with
                            | Request.Message message when not message.context_only -> Some(pending.target, message)
                            | _ -> None))

                let queuedMessages =
                    state.queued
                    |> Map.toList
                    |> List.collect (fun (target, messages) ->
                        messages
                        |> List.filter (fun message -> not message.context_only)
                        |> List.map (fun message -> target, message))

                let queuedIds =
                    state.queued
                    |> Map.toSeq
                    |> Seq.collect (fun (_, messages) -> messages |> Seq.map _.id)
                    |> Set.ofSeq

                let retained =
                    state.pending
                    |> Map.filter (fun _ request ->
                        match request.request with
                        | Request.Message _ -> true
                        | _ -> false)

                let next =
                    { state with
                        connected = false
                        pendingCopy = None
                        pending = retained
                        metadataRefresh = []
                        capabilities =
                            state.capabilities
                            |> Map.map (fun _ view ->
                                { view with
                                    status = "unavailable"
                                    cursor = None
                                    notice = Some "Disconnected. Refresh capabilities after reconnecting." })
                        queued = Map.empty
                        feedback =
                            ClientFeedback.report
                                "connection"
                                (string (state.feedback.sequence + 1L))
                                None
                                ("Disconnected: "
                                 + reason
                                 + ". Pending admission is unknown; inspect or retry the same request explicitly.")
                                (state.pending
                                 |> Map.fold
                                     (fun feedback id pending ->
                                         if pending.current && pending.operation = "session_metadata" then
                                             ClientFeedback.report
                                                 (requestOwner pending)
                                                 id
                                                 (Some pending.target)
                                                 "Disconnected before Session metadata arrived."
                                                 feedback
                                         else
                                             feedback)
                                     state.feedback) }

                let views =
                    next.conversations
                    |> Map.map (fun _ view ->
                        { view with
                            historyRequest = None
                            desiredHistoryTarget = None
                            reveal = None
                            items =
                                view.items
                                |> Map.map (fun _ item ->
                                    if item.state = "sharing" then
                                        { item with
                                            state = "unconfirmed"
                                            label = item.label.Replace(" · sharing", " · share unconfirmed") }
                                    elif item.state = "streaming" then
                                        { item with
                                            state = "interrupted"
                                            label = "Interrupted · output may be incomplete"
                                            availability = Some "partial" }
                                    else
                                        item) })

                let next = { next with conversations = views }

                let next =
                    (next, pendingMessages)
                    ||> List.fold (fun current (target, message) -> recoverMessage target message "unknown" current)

                let next =
                    (next, queuedMessages)
                    ||> List.fold (fun current (target, message) -> recoverMessage target message "not sent" current)

                { next with
                    submittedDrafts = next.submittedDrafts |> Map.filter (fun id _ -> not (queuedIds.Contains id)) },
                []
        | ClientEvent.Reconnected ->
            let next =
                { state with
                    connected = true
                    sessionInstance = None
                    metadataRefresh =
                        state.selected :: (state.conversations |> Map.keys |> Seq.toList)
                        |> List.distinct
                    feedback =
                        ClientFeedback.progress
                            ("Reconnected; refreshing Session state and retained history.")
                            (ClientFeedback.resolve "connection" state.feedback) }

            history next.selected None None next
        | ClientEvent.ShellOutput(target, id, text) ->
            let view = state.conversations[target]

            match view.items.TryFind("shell:" + id) with
            | Some previous ->
                let prior = previous.text

                let content =
                    if text.StartsWith(prior, StringComparison.Ordinal) then
                        ClientText.append (text.Substring prior.Length) previous.textContent
                    else
                        ClientText.ofString text

                add target { previous with textContent = content } state, []
            | None -> state, []
        | ClientEvent.ShellFinished(target, id, share, result) ->
            let text =
                [ if result.captured && result.output <> "" then
                      result.output
                  if not result.captured then
                      "[Command output was not captured]"
                  if result.screenOmitted then
                      "[Screen-control output omitted]"
                  if result.partial then
                      "[Command output capture partial]"
                  if result.truncated then
                      "[Output capture limit reached]" ]
                |> String.concat "\n"

            let outcome =
                result.problem
                |> Option.defaultValue (
                    if result.interrupted then
                        "Interrupted"
                    else
                        result.exitCode
                        |> Option.map (sprintf "Exit %d")
                        |> Option.defaultValue "Outcome unknown"
                )

            // The model's sourced execution record and the displayed output have
            // different purposes. Keep exact boundaries so reopening can project
            // the output without parsing or removing command-produced text.
            let prefix =
                "User shell: "
                + result.command
                + "\nDirectory: "
                + result.directory
                + "\n"
                + outcome
                + "\n"

            let metadata =
                JsonSerializer.SerializeToElement
                    {| command = result.command
                       directory = result.directory
                       host = state.machineName
                       exit_code = result.exitCode
                       interrupted = result.interrupted
                       captured = result.captured
                       truncated = result.truncated
                       output_kind = "stdio"
                       screen_omitted = result.screenOmitted
                       partial = result.partial
                       problem = result.problem
                       output_offset = prefix.Length
                       output_length = result.output.Length |}

            let next =
                change
                    target
                    (fun v ->
                        { v with
                            shellRunning = None
                            shellPending = false })
                    state
                |> add
                    target
                    { item
                          ("shell:" + id)
                          "shell"
                          ("User shell · "
                           + result.command
                           + " · "
                           + outcome
                           + (if share then "" else " · local only"))
                          result.output
                          ClientItemSource.Local
                          "complete" with
                        metadata = Some metadata }

            if not share then
                next, []
            else
                let sent, effects =
                    beginMessage target [] ("shell-" + id) (prefix + text) true (Some metadata) next

                let accepted =
                    sent.pending.ContainsKey("shell-" + id)
                    || (sent.queued.TryFind target
                        |> Option.exists (List.exists (fun message -> message.id = "shell-" + id)))

                if accepted then
                    sent, effects
                else
                    change
                        target
                        (fun view ->
                            { view with
                                items =
                                    view.items
                                    |> Map.change
                                        ("shell:" + id)
                                        (Option.map (fun item ->
                                            { item with
                                                label = item.label + " · not shared" })) })
                        sent,
                    effects
        | ClientEvent.Received notification ->
            match notification with
            | Notification.Session snapshot when
                state.sessionInstance |> Option.exists ((<>) snapshot.instance)
                || (state.sessions.TryFind snapshot.session
                    |> Option.exists (fun previous ->
                        previous.instance = snapshot.instance && previous.revision > snapshot.revision))
                ->
                state, []
            | Notification.Session snapshot ->
                let bindingChanged =
                    state.sessions.TryFind snapshot.session
                    |> Option.exists (fun previous -> previous.binding <> snapshot.binding)

                let key =
                    state.conversations
                    |> Map.tryFindKey (fun _ view -> view.session = Some snapshot.session)
                    |> Option.defaultWith (fun () ->
                        if state.conversations.ContainsKey snapshot.selector then
                            snapshot.selector
                        else
                            snapshot.session)

                let next =
                    { state with
                        sessionInstance = Some snapshot.instance
                        sessions = state.sessions.Add(snapshot.session, snapshot)
                        metadataRefresh = state.metadataRefresh |> List.filter ((<>) key)
                        feedback = ClientFeedback.resolve (operationOwner key "session_metadata") state.feedback }

                let next =
                    change
                        key
                        (fun v ->
                            { v with
                                session = Some snapshot.session
                                workdir = snapshot.binding.workdir
                                modelChoice = BindingChoice.Inherited(Some snapshot.binding.model)
                                effortChoice = BindingChoice.Inherited snapshot.binding.reasoning_effort
                                historyRequest =
                                    if v.session = Some snapshot.session then
                                        v.historyRequest
                                    else
                                        None
                                desiredHistoryTarget =
                                    if v.session = Some snapshot.session then
                                        v.desiredHistoryTarget
                                    else
                                        None
                                reveal = if v.session = Some snapshot.session then v.reveal else None })
                        next

                let attention =
                    let waitingGoal =
                        snapshot.goal |> Option.exists (fun goal -> goal.state = "waiting")

                    let ended =
                        List.contains snapshot.state [ "completed"; "failed"; "closed"; "ended" ]

                    if
                        snapshot.blocked_calls.IsEmpty
                        && (ended || (snapshot.state <> "paused" && not waitingGoal))
                    then
                        next.attention.Remove snapshot.session
                    else
                        next.attention.Add snapshot.session

                let capabilities =
                    if bindingChanged then
                        next.capabilities
                        |> Map.change
                            key
                            (Option.map (fun view ->
                                { view with
                                    status = "unavailable"
                                    cursor = None
                                    notice = Some "Session binding changed. Refresh capabilities." }))
                    else
                        next.capabilities

                { next with
                    attention = attention
                    capabilities = capabilities
                    pending =
                        if bindingChanged then
                            next.pending
                            |> Map.map (fun _ pending ->
                                if pending.target = key && pending.operation = "capabilities" then
                                    { pending with current = false }
                                else
                                    pending)
                        else
                            next.pending },
                []
            | Notification.Accepted(id, session, input, sequence) ->
                match state.pending.TryFind id with
                | None -> state, []
                | Some pending ->
                    let wasRestored = isRestored id state

                    let next =
                        { state with
                            pending = state.pending.Remove id
                            messageOrder = state.messageOrder |> List.filter ((<>) id)
                            submittedDrafts = state.submittedDrafts.Remove id
                            recoveredDrafts =
                                state.recoveredDrafts
                                |> Map.change id (Option.map (fun draft -> { draft with admission = "accepted" }))
                            retainedNewerDrafts = markRetainedAdmission id "accepted" state.retainedNewerDrafts
                            panel =
                                state.panel
                                |> Option.map (fun panel ->
                                    if panel.request = Some id then
                                        { panel with request = None }
                                    else
                                        panel)
                            settings =
                                if state.settings.request = Some id then
                                    { state.settings with request = None }
                                else
                                    state.settings
                            feedback =
                                if wasRestored then
                                    ClientFeedback.progress
                                        "Admission confirmed. The restored draft remains in the composer; review it before sending again."
                                        state.feedback
                                else
                                    state.feedback }

                    match pending.request with
                    | Request.Message message ->
                        let inputId = "input:" + input
                        let confirmedId = shellDisplayId message |> Option.defaultValue inputId

                        let next =
                            match shellDisplayId message with
                            | Some displayId ->
                                { next with
                                    shellInputs = next.shellInputs.Add("input:" + input, displayId) }
                            | None -> next

                        let next =
                            change
                                pending.target
                                (fun v ->
                                    let v =
                                        if confirmedId <> inputId then
                                            ConversationItems.remove (Set.singleton inputId) v
                                        else
                                            v

                                    { ConversationItems.rename ("pending:" + id) confirmedId v with
                                        session = Some session })
                                next

                        let label =
                            if message.context_only then
                                "User shell · shared"
                            else
                                "You"

                        let kind = if message.context_only then "shell" else "user"

                        let next =
                            add
                                pending.target
                                (item inputId kind label message.text (ClientItemSource.Record sequence) "complete")
                                next

                        let waiting = next.queued.TryFind pending.target |> Option.defaultValue []

                        let next =
                            { next with
                                queued = next.queued.Remove pending.target }

                        let next, historyEffects = history pending.target None None next

                        if not next.connected then
                            next, historyEffects
                        else
                            waiting
                            |> List.fold
                                (fun (current, effects) queued ->
                                    let request =
                                        { queued with
                                            session = None
                                            session_id = Some session
                                            workdir = None
                                            model = None
                                            reasoning_effort = None }

                                    let updated, emitted =
                                        send pending.target "message" (Request.Message request) current

                                    updated, effects @ emitted)
                                (next, historyEffects)
                    | _ ->
                        { next with
                            feedback =
                                ClientFeedback.progress "Accepted; waiting for the resulting state." next.feedback },
                        []
            | Notification.Problem problem ->
                let pending = problem.id |> Option.bind state.pending.TryFind

                let failedRecordText =
                    pending
                    |> Option.bind (fun request ->
                        request.recordRead
                        |> Option.map (fun read -> request.target, read.entry, read.record, read.field))

                let copyFailed =
                    failedRecordText
                    |> Option.bind (fun (target, entry, record, field) ->
                        pendingCopyField target entry record field state)
                    |> Option.isSome

                let next =
                    { state with
                        pendingCopy = if copyFailed then None else state.pendingCopy
                        recordProgress =
                            failedRecordText
                            |> Option.map state.recordProgress.Remove
                            |> Option.defaultValue state.recordProgress
                        pending =
                            problem.id
                            |> Option.map state.pending.Remove
                            |> Option.defaultValue state.pending
                        messageOrder =
                            problem.id
                            |> Option.map (fun id -> state.messageOrder |> List.filter ((<>) id))
                            |> Option.defaultValue state.messageOrder

                        panel =
                            state.panel
                            |> Option.map (fun p ->
                                if p.request = problem.id then
                                    { p with
                                        notice = Some problem.text
                                        request = None }
                                else
                                    p)
                        settings =
                            if state.settings.request = problem.id then
                                { state.settings with
                                    request = None
                                    notice = Some problem.text }
                            else
                                state.settings }

                match pending with
                | Some request ->
                    let next =
                        change
                            request.target
                            (fun v ->
                                let failedDefaults =
                                    request.operation = "configuration" && currentDefaults request state

                                { v with
                                    modelChoice =
                                        if failedDefaults then
                                            v.modelChoice.withDefault None
                                        else
                                            v.modelChoice
                                    effortChoice =
                                        if failedDefaults then
                                            v.effortChoice.withDefault None
                                        else
                                            v.effortChoice
                                    reader =
                                        v.reader
                                        |> Option.map (fun reader ->
                                            if reader.request = problem.id then
                                                { reader with
                                                    request = None
                                                    notice = Some problem.text }
                                            else
                                                reader) })
                            next

                    match request.request with
                    | Request.Message message ->
                        let waiting =
                            if message.session_id.IsNone then
                                next.queued.TryFind request.target |> Option.defaultValue []
                            else
                                []

                        let affectedIds = message.id :: (waiting |> List.map _.id)

                        let next =
                            change
                                request.target
                                (ConversationItems.remove (
                                    affectedIds |> List.map (fun id -> "pending:" + id) |> Set.ofList
                                ))
                                next

                        let next =
                            { next with
                                queued = next.queued.Remove request.target }

                        let next, toRecover =
                            if message.context_only then
                                let next =
                                    match shellDisplayId message with
                                    | Some displayId ->
                                        change
                                            request.target
                                            (fun view ->
                                                { view with
                                                    items =
                                                        view.items
                                                        |> Map.change
                                                            displayId
                                                            (Option.map (fun entry ->
                                                                { entry with
                                                                    state = "complete"
                                                                    label =
                                                                        entry.label
                                                                            .Replace(" · sharing", "")
                                                                            .Replace(" · share unconfirmed", "")
                                                                        + " · not shared" })) })
                                            next
                                    | None -> next

                                next, waiting
                            else
                                next, message :: waiting

                        let next =
                            (next, toRecover)
                            ||> List.fold (fun current queued -> recoverMessage request.target queued "refused" current)

                        { next with
                            submittedDrafts =
                                affectedIds
                                |> List.fold (fun drafts id -> drafts.Remove id) next.submittedDrafts
                            retainedNewerDrafts = markRetainedAdmission message.id "refused" next.retainedNewerDrafts },
                        []
                    | Request.Control(_, ControlRequest.Goal _) ->
                        { next with
                            metadataRefresh = (next.metadataRefresh @ [ request.target ]) |> List.distinct },
                        []
                    | _ when request.operation = "capabilities" ->
                        let capabilities =
                            if request.current then
                                next.capabilities
                                |> Map.change
                                    request.target
                                    (Option.map (fun view ->
                                        { view with
                                            status = "failed"
                                            notice = Some problem.text }))
                            else
                                next.capabilities

                        { next with
                            capabilities = capabilities },
                        []
                    | _ when request.operation = "history" ->
                        let id = problem.id.Value

                        let next =
                            change
                                request.target
                                (fun view ->
                                    match view.historyRequest with
                                    | Some(current, around) when current = id && view.reveal = around ->
                                        { view with reveal = None }
                                    | _ -> view)
                                next

                        finishHistory request.target id next
                    | _ -> next, []
                | None -> next, []
            | Notification.Query(kind, id, data) ->
                match state.pending.TryFind id with
                | None -> state, []
                | Some pending ->
                    let next =
                        { state with
                            pending = state.pending.Remove id }

                    if pending.operation = "session_metadata" then
                        if not pending.current then
                            next, []
                        else
                            let requestedSession =
                                match pending.request with
                                | Request.Sessions(_, query) -> query.session_id |> Option.defaultValue ""
                                | _ -> ""

                            let currentSession =
                                state.conversations.TryFind pending.target |> Option.bind _.session

                            if currentSession <> Some requestedSession then
                                next, []
                            else
                                let snapshot =
                                    match kind, ClientJson.array "entries" data with
                                    | "sessions", [ entry ] when ClientJson.text "session" entry = requestedSession ->
                                        try
                                            entry.Deserialize<SessionSnapshot>()
                                            |> Option.ofObj
                                            |> Option.filter (fun decoded ->
                                                decoded.binding.workdir <> "" && decoded.session = requestedSession)
                                        with
                                        | :? JsonException
                                        | :? NotSupportedException -> None
                                    | _ -> None

                                match snapshot with
                                | None ->
                                    let reason = "Session metadata is unavailable. Refresh to try again."

                                    { next with
                                        feedback = requestFeedback pending id reason next },
                                    []
                                | Some snapshot -> updateCore (ClientEvent.Received(Notification.Session snapshot)) next
                    elif pending.operation = "capabilities" then
                        let current = state.capabilities.TryFind pending.target

                        let requestQuery, requestCursor =
                            match pending.request with
                            | Request.Execute(_, RequestOperation.Settings _, payload) ->
                                ClientJson.text "query" payload, (ClientJson.text "cursor" payload |> nonempty)
                            | _ -> "", None

                        match current with
                        | Some view when
                            pending.current
                            && view.query = requestQuery
                            && view.sessionId = ClientJson.text "session_id" data
                            ->
                            let version = ClientJson.text "version" data

                            let compatible =
                                requestCursor.IsNone || (view.version = version && view.cursor = requestCursor)

                            let updated =
                                if compatible then
                                    { view with
                                        entries =
                                            (view.entries @ ClientJson.array "entries" data)
                                            |> List.distinctBy (ClientJson.text "id")
                                        cursor = ClientJson.text "cursor" data |> nonempty
                                        version = version
                                        status = "ready"
                                        notice = None }
                                else
                                    { view with
                                        status = "failed"
                                        cursor = None
                                        notice = Some "Capabilities changed while paging. Refresh the list." }

                            { next with
                                capabilities = next.capabilities.Add(pending.target, updated) },
                            []
                        | _ -> next, []
                    elif pending.operation = "rename" && kind = "renamed" then
                        let title =
                            match pending.request with
                            | Request.Rename(_, request) -> request.title
                            | _ -> ""

                        { next with
                            feedback = ClientFeedback.progress "Session renamed." next.feedback }
                        |> clearRenameDraft pending.target title,
                        []
                    elif pending.operation = "rename" then
                        { next with
                            feedback = requestFeedback pending id "Unexpected rename response." next },
                        []
                    elif pending.contentRead.IsSome then
                        let read = pending.contentRead.Value
                        let displayId, record, index = read.entry, read.record, read.part
                        let digest, offset = read.digest, read.offset

                        let currentSource =
                            next.conversations.TryFind pending.target
                            |> Option.bind (tryItem displayId)
                            |> Option.exists (fun item ->
                                (item.record |> Option.defaultValue displayId) = record
                                && (item.parts |> List.tryItem index |> Option.bind _.digest) = Some digest)

                        let start = ClientJson.number "range_start" data
                        let finish = ClientJson.number "range_end" data
                        let total = ClientJson.number "byte_length" data
                        let base64 = ClientJson.text "base64" data

                        let validBytes =
                            try
                                let bytes = Convert.FromBase64String base64
                                int64 bytes.Length = finish - start
                            with :? FormatException ->
                                false

                        if not currentSource then
                            next, []
                        elif
                            ClientJson.text "digest" data <> digest
                            || start <> offset
                            || finish < start
                            || finish > total
                            || ClientJson.flag "complete" data <> (finish = total)
                            || (not (ClientJson.flag "complete" data) && finish = start)
                            || not validBytes
                        then
                            { next with
                                feedback =
                                    requestFeedback pending id ("Content bytes did not match the requested range.") next },
                            []
                        else
                            change
                                pending.target
                                (mapItem displayId (fun item ->
                                    { item with
                                        contentSlices = item.contentSlices.Add(index, data.Clone()) }))
                                next,
                            []
                    elif pending.recordRead.IsSome then
                        let read = pending.recordRead.Value
                        let displayId, record, field = read.entry, read.record, read.field
                        let key = pending.target, displayId, record, field

                        let offset, previous =
                            next.recordProgress.TryFind key
                            |> Option.defaultValue (0L, ClientText.ofString "")

                        let start = ClientJson.number "range_start" data
                        let finish = ClientJson.number "range_end" data
                        let complete = ClientJson.flag "complete" data
                        let total = ClientJson.number "total_bytes" data
                        let chunk = ClientJson.text "text" data

                        let copyField = pendingCopyField pending.target displayId record field next

                        let copying = copyField.IsSome

                        let currentRecord =
                            next.conversations.TryFind pending.target
                            |> Option.bind (tryItem displayId)
                            |> Option.map (fun item -> item.record |> Option.defaultValue displayId)

                        if currentRecord <> Some record then
                            { next with
                                pendingCopy = if copying then None else next.pendingCopy
                                recordProgress = next.recordProgress.Remove key
                                feedback =
                                    if copying then
                                        requestFeedback
                                            pending
                                            id
                                            "The copied item changed before its text loaded."
                                            next
                                    else
                                        next.feedback },
                            []
                        elif
                            ClientJson.text "entry" data <> displayId
                            || ClientJson.text "field" data <> field
                            || start <> read.offset
                            || start <> offset
                            || finish < start
                            || finish > total
                            || complete <> (finish = total)
                            || int64 (System.Text.Encoding.UTF8.GetByteCount chunk) <> finish - start
                            || (not complete && finish = start)
                        then
                            { next with
                                pendingCopy = if copying then None else next.pendingCopy
                                feedback =
                                    requestFeedback
                                        pending
                                        id
                                        ("Record text response did not match the requested range.")
                                        next },
                            []
                        else
                            let accumulated = ClientText.append chunk previous

                            if complete then
                                let combined = ClientText.materialize accumulated

                                let doneState =
                                    { next with
                                        pendingCopy = if copying then None else next.pendingCopy
                                        feedback =
                                            if copying then
                                                { next.feedback with transient = None }
                                            else
                                                next.feedback
                                        recordProgress = next.recordProgress.Remove key }

                                let completed =
                                    change
                                        pending.target
                                        (mapItem displayId (fun item ->
                                            if (item.record |> Option.defaultValue displayId) <> record then
                                                item
                                            else
                                                { item with
                                                    textContent =
                                                        if field = "text" then
                                                            ClientText.ofString combined
                                                        else
                                                            item.textContent
                                                    arguments =
                                                        if field = "arguments" then
                                                            Some combined
                                                        else
                                                            item.arguments
                                                    availability =
                                                        if field = "text" then Some "exact" else item.availability
                                                    fullText = item.fullText.Add(field, combined) }))
                                        doneState

                                match copyField with
                                | Some requestedField when next.selected = pending.target ->
                                    match tryItem displayId completed.conversations[pending.target] with
                                    | Some source ->
                                        match copyFieldText source requestedField combined with
                                        | Ok copied -> completed, [ ClientEffect.Copy copied ]
                                        | Error problem ->
                                            { completed with
                                                feedback = requestFeedback pending id problem completed },
                                            []
                                    | None ->
                                        { completed with
                                            feedback =
                                                requestFeedback
                                                    pending
                                                    id
                                                    ("The copied item is no longer available.")
                                                    completed },
                                        []
                                | _ -> completed, []
                            else
                                let continuing =
                                    { next with
                                        recordProgress = next.recordProgress.Add(key, (finish, accumulated)) }

                                loadRecordText pending.target displayId record field finish continuing
                    elif pending.operation = "configuration" then
                        let projectMatches =
                            ClientJson.field "project" data
                            |> Option.filter (fun project -> project.ValueKind = JsonValueKind.Object)
                            |> Option.forall (fun project ->
                                state.conversations.TryFind pending.target
                                |> Option.exists (fun view -> view.workdir = ClientJson.text "workdir" project))

                        if not (currentDefaults pending state) || not projectMatches then
                            next, []
                        else
                            let configured =
                                { next with
                                    configuration = Some(data.Clone()) }

                            let next =
                                change
                                    pending.target
                                    (fun view ->
                                        if view.session.IsSome then
                                            view
                                        else
                                            let defaults = draft configured view.workdir

                                            { view with
                                                modelChoice = view.modelChoice.withDefault defaults.model
                                                effortChoice = view.effortChoice.withDefault defaults.effort })
                                    configured

                            let demo =
                                ClientJson.field "effective" data
                                |> Option.exists (fun value ->
                                    ClientJson.text "kind" value = "stub" || ClientJson.text "model" value = "echo")

                            { next with
                                feedback =
                                    if demo && pending.target = next.selected then
                                        ClientFeedback.progress "Demo echo · /settings for a real model." next.feedback
                                    else
                                        next.feedback },
                            []
                    elif
                        (pending.operation = "get" || pending.operation = "set_defaults")
                        && next.settings.request = Some id
                    then
                        { next with
                            settings =
                                { next.settings with
                                    request = None
                                    data = Some(data.Clone())
                                    notice =
                                        if pending.operation = "get" then
                                            None
                                        else
                                            Some "Defaults saved. Restart the backend to apply them." } },
                        []
                    elif
                        pending.operation = "history"
                        && not (currentHistory pending.target id pending.request next)
                    then
                        next, []
                    elif pending.operation = "history" then
                        let entries =
                            ClientJson.array "entries" data
                            |> List.map decodeItem
                            |> List.filter (fun entry ->
                                not (
                                    List.contains
                                        entry.kind
                                        [ "model"
                                          "reply"
                                          "attempt"
                                          "control"
                                          "tool_result"
                                          "pending_result"
                                          "input" ]
                                ))

                        let next =
                            change
                                pending.target
                                (fun view ->
                                    let items =
                                        entries
                                        |> List.fold
                                            (fun items entry ->
                                                let entry = sharedShell next view entry
                                                let merged = mergeItem (Map.tryFind entry.id items) entry
                                                Map.add entry.id merged items)
                                            view.items

                                    ConversationItems.mergeHistory items view)
                                next

                        let freshCursor = ClientJson.text "cursor" data |> nonempty

                        let paging =
                            match pending.request with
                            | Request.ReadHistory(_, { view = HistoryReadView.Conversation query }) ->
                                query.cursor.IsSome
                            | _ -> false

                        change
                            pending.target
                            (fun v ->
                                { v with
                                    cursor =
                                        if paging || not v.historyLoaded then
                                            freshCursor
                                        else
                                            v.cursor |> Option.orElse freshCursor
                                    historyLoaded = true })
                            next
                        |> finishHistory pending.target id
                    elif pending.operation = "capture" then
                        let next =
                            { next with
                                panel =
                                    next.panel
                                    |> Option.map (fun panel ->
                                        if pending.target = next.selected && panel.request = Some id then
                                            { panel with request = None }
                                        else
                                            panel) }

                        let token = ClientJson.text "token" data

                        let matchingDraft =
                            pending.referenceDraft
                            |> Option.forall (fun (key, version, _, _) ->
                                state.interaction.editors.TryFind key
                                |> Option.exists (fun editor -> editor.Version = version))

                        if not matchingDraft then
                            { next with
                                feedback =
                                    requestFeedback
                                        pending
                                        id
                                        ("Reference selection changed; the newer draft was kept.")
                                        next },
                            []
                        elif token = "" then
                            { next with
                                feedback = requestFeedback pending id "Reference capture failed: no capture token." next },
                            []
                        else
                            let closeReferencePanel =
                                (state.interaction.referenceOrigin
                                 |> Option.exists (fun (target, _) -> target = pending.target))
                                && (state.panel
                                    |> Option.exists (fun panel -> panel.name = "reference" && panel.request = Some id))

                            let reference =
                                let label =
                                    let path = ClientJson.text "path" data

                                    if path <> "" then
                                        path
                                    else
                                        data
                                        |> ClientJson.field "source"
                                        |> Option.map (ClientJson.text "id")
                                        |> Option.defaultValue "Selection"

                                { token = token
                                  label = label
                                  source = data.Clone() }

                            let next =
                                change
                                    pending.target
                                    (fun v ->
                                        { v with
                                            references = v.references @ [ reference ] })
                                    { next with
                                        feedback =
                                            if pending.target = next.selected then
                                                ClientFeedback.progress
                                                    ("Added " + reference.label + " to message.")
                                                    next.feedback
                                            else
                                                next.feedback }

                            let next =
                                match pending.referenceDraft with
                                | Some(key, _, start, length) ->
                                    updateEditor
                                        key
                                        (fun editor ->
                                            ((editor.SetCursor start).SetCursor(start + length, true)).Insert "")
                                        next
                                | None -> next

                            (if closeReferencePanel then
                                 { next with
                                     panel = None
                                     interaction =
                                         { next.interaction with
                                             referenceOrigin = None } }
                             else
                                 next),
                            []
                    elif pending.operation = "detail" then
                        let next =
                            { next with
                                panel =
                                    next.panel
                                    |> Option.map (fun panel ->
                                        if panel.request = Some id then
                                            { panel with request = None }
                                        else
                                            panel) }

                        let groups =
                            ClientJson.array "entries" data |> List.map decodeItem |> List.groupBy _.call

                        change
                            pending.target
                            (fun view ->
                                let details =
                                    (view.toolDetails, groups)
                                    ||> List.fold (fun details (callId, records) ->
                                        match callId with
                                        | Some call -> details.Add(call, records)
                                        | None -> details)

                                { view with toolDetails = details })
                            next,
                        []
                    elif pending.operation = "preview" || pending.operation = "git_diff" then
                        match next.panel with
                        | Some panel when panel.request = Some id && pending.target = next.selected ->
                            { next with
                                panel =
                                    Some
                                        { panel with
                                            request = None
                                            data = Some(data.Clone())
                                            notice = None } },
                            []
                        | _ ->
                            change
                                pending.target
                                (fun view ->
                                    { view with
                                        reader =
                                            view.reader
                                            |> Option.map (fun reader ->
                                                if reader.request = Some id then
                                                    { reader with
                                                        request = None
                                                        data = Some(data.Clone())
                                                        notice = None }
                                                else
                                                    reader) })
                                next,
                            []
                    else
                        let currentDirectoryRequest =
                            if pending.operation = "list" then
                                match pending.request with
                                | Request.Execute(_, RequestOperation.Workspace _, request) ->
                                    let path =
                                        ClientJson.text "path" request
                                        |> directoryKey (state.conversations[pending.target].workdir)

                                    (state.panelModels.TryFind pending.target
                                     |> Option.bind (fun model -> model.directoryRequests.TryFind path)) = Some id
                                | _ -> false
                            else
                                true

                        let panel =
                            next.panel
                            |> Option.map (fun p ->
                                if
                                    p.request = Some id && pending.target = next.selected && currentDirectoryRequest
                                then
                                    { p with
                                        request = None
                                        data = Some data
                                        notice = None }
                                elif p.request = Some id && pending.target = next.selected then
                                    { p with
                                        request = None
                                        data = None
                                        notice = Some "Workspace changed. Refresh to browse." }
                                else
                                    p)

                        let panelModels =
                            match panel, pending.request with
                            | Some current, Request.Execute(_, RequestOperation.Workspace _, payload) when
                                (current.name = "files" || current.name = "reference")
                                && (state.panel |> Option.exists (fun previous -> previous.request = Some id))
                                && pending.operation = "search"
                                && (ClientJson.field "hits" data |> Option.isSome)
                                ->
                                let model =
                                    next.panelModels.TryFind pending.target
                                    |> Option.defaultValue TerminalPanelModel.empty

                                next.panelModels.Add(
                                    pending.target,
                                    { model with
                                        fileSearchResult =
                                            Some(ClientJson.text "query" payload, ClientJson.text "path" payload) }
                                )
                            | _ -> next.panelModels

                        { next with
                            panel = panel
                            panelModels = panelModels },
                        []
            | Notification.Call call ->
                match state.calls.TryFind call.call with
                | Some prior when prior.sequence > call.sequence -> state, []
                | _ ->
                    let target = keyFor call.session state

                    let next =
                        { state with
                            calls = state.calls.Add(call.call, call) }

                    let preview =
                        call.result
                        |> Option.orElse call.problem
                        |> Option.orElse call.arguments
                        |> Option.defaultValue ""

                    let displayState =
                        if call.state = "blocked" then
                            "blocked"
                        elif call.retry_at.IsSome then
                            "retry"
                        elif call.state = "settled" && call.problem.IsSome then
                            "failed"
                        else
                            call.state

                    let displayLabel =
                        if displayState = "failed" || displayState = "blocked" || displayState = "retry" then
                            call.target
                            + (call.problem
                               |> Option.map (fun problem ->
                                   " · "
                                   + (if problem.Length > 80 then
                                          problem.Substring(0, 80) + "…"
                                      else
                                          problem))
                               |> Option.defaultValue "")
                        else
                            call.target

                    let entry =
                        { item
                              ("call:" + call.call)
                              "tool"
                              displayLabel
                              preview
                              (ClientItemSource.Record call.sequence)
                              displayState with
                            call = Some call.call
                            attempt = call.attempt
                            arguments = call.arguments }

                    let next =
                        if call.target = "model" || call.target = "reply" then
                            next
                        else
                            add target entry next

                    let next =
                        if state.calls.TryFind call.call = Some call then
                            next
                        else
                            change
                                target
                                (fun view ->
                                    { view with
                                        toolDetails = view.toolDetails.Remove call.call })
                                next

                    let next =
                        if call.state = "settled" && call.problem.IsSome then
                            change
                                target
                                (fun view ->
                                    let items =
                                        view.items
                                        |> Map.map (fun _ i ->
                                            if
                                                i.turn = Some call.call
                                                && i.state = "streaming"
                                                && (call.attempt.IsNone || i.attempt = call.attempt)
                                            then
                                                { i with
                                                    state = "interrupted"
                                                    label =
                                                        "Interrupted"
                                                        + (call.problem
                                                           |> Option.map (fun p -> " · " + p)
                                                           |> Option.defaultValue "") }
                                            else
                                                i)

                                    { view with items = items })
                                next
                        else
                            next

                    if call.state <> "running" then
                        history target None None next
                    else
                        next, []
            | Notification.Delta(session, turn, attempt, reasoning, text) ->
                let current = state.calls.TryFind turn

                if
                    current
                    |> Option.exists (fun c -> c.state <> "running" || c.attempt <> Some attempt)
                then
                    state, []
                else
                    let target = keyFor session state
                    let id = "stream:" + turn + ":" + attempt + (if reasoning then ":reasoning" else "")

                    let view =
                        state.conversations.TryFind target |> Option.defaultValue (fresh state.workdir)

                    let textContent =
                        view.items.TryFind id
                        |> Option.map _.textContent
                        |> Option.defaultValue (ClientText.ofString "")
                        |> ClientText.append text

                    let entry =
                        { item
                              id
                              (if reasoning then "reasoning" else "assistant")
                              (if reasoning then "Reasoning" else "Agent")
                              ""
                              ClientItemSource.Local
                              "streaming" with
                            textContent = textContent
                            turn = Some turn
                            attempt = Some attempt }

                    if
                        view.items.TryFind id
                        |> Option.exists (fun item ->
                            item.source <> ClientItemSource.Local || item.state <> "streaming")
                    then
                        state, []
                    else
                        add target entry state, []
            | Notification.Reply(session, call, sequence, text, turn, attempt) ->
                let target = keyFor session state

                let id =
                    match turn, attempt with
                    | Some t, Some a -> "stream:" + t + ":" + a
                    | _ -> "call:" + call

                let previous =
                    state.conversations.TryFind target
                    |> Option.bind (fun view -> view.items.TryFind id)

                let parts =
                    match previous |> Option.map _.source with
                    | Some(ClientItemSource.Reply parts) -> parts
                    | _ -> Map.empty

                if
                    parts.ContainsKey call
                    || (previous |> Option.exists (fun item -> item.recordPosition.IsSome))
                then
                    state, []
                else
                    let parts = parts.Add(call, (sequence, text))

                    let combined =
                        parts
                        |> Map.toList
                        |> List.sortBy (fun (call, (sequence, _)) -> sequence, call)
                        |> List.map (snd >> snd)
                        |> String.concat ""

                    let exact = previous |> Option.bind (fun item -> item.fullText.TryFind "text")

                    let displayed, availability =
                        match exact, previous with
                        | Some retained, _ -> ClientText.ofString retained, "exact"
                        | None, Some prior when ClientText.length prior.textContent > combined.Length ->
                            prior.textContent, "provisional"
                        | _ -> ClientText.ofString combined, "chunked"

                    let entry =
                        { item id "assistant" "Agent" combined (ClientItemSource.Reply parts) "complete" with
                            textContent = displayed
                            call = Some call
                            turn = turn
                            attempt = attempt
                            record = attempt |> Option.orElse (Some("call:" + call))
                            // A reply event confirms execution, but its text may only be
                            // a preview. Preserve a longer live body until the record is read.
                            availability = Some availability
                            fullText =
                                exact
                                |> Option.map (fun text -> Map.ofList [ "text", text ])
                                |> Option.defaultValue Map.empty }

                    let next = change target (ConversationItems.put entry) state

                    if availability = "provisional" && next.connected && target = next.selected then
                        loadRecordText target id (entry.record |> Option.defaultValue id) "text" 0L next
                    else
                        next, []
            | Notification.Goal(session, _, goal) ->
                let sessions =
                    state.sessions
                    |> Map.change session (Option.map (fun s -> { s with goal = Some goal }))

                let attention =
                    match sessions.TryFind session with
                    | Some snapshot ->
                        let ended =
                            List.contains snapshot.state [ "completed"; "failed"; "closed"; "ended" ]

                        if
                            snapshot.blocked_calls.IsEmpty
                            && (ended || (snapshot.state <> "paused" && goal.state <> "waiting"))
                        then
                            state.attention.Remove session
                        else
                            state.attention.Add session
                    | None -> state.attention

                { state with
                    sessions = sessions
                    attention = attention },
                []
