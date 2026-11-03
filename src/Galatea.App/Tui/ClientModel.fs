namespace Galatea.Tui

open System
open System.IO
open System.Text
open System.Text.Json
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

    let optionalText name value =
        field name value
        |> Option.bind (fun item ->
            if item.ValueKind = JsonValueKind.String then
                Option.ofObj (item.GetString())
            else
                None)

    let text name value =
        optionalText name value |> Option.defaultValue ""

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
      parts: HistoryPart list
      availability: ContentAvailability option
      partCount: int64 option
      fullText: Map<RecordField, string>
      contentSlices: Map<int, ContentSlice>
      metadata: JsonElement option }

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
            && item.metadata
               |> Option.exists (fun metadata -> ClientJson.field "output_offset" metadata |> Option.isSome))

    /// Output coordinates count UTF-16 characters in the complete sourced message.
    let outputText (item: ClientItem) (text: string) =
        if item.kind = ItemKind.Shell then
            Ok text
        else
            let number name =
                item.metadata
                |> Option.bind (ClientJson.field name)
                |> Option.bind (fun value ->
                    if value.ValueKind = JsonValueKind.Number then
                        match value.TryGetInt64() with
                        | true, n -> Some n
                        | _ -> None
                    else
                        None)

            match number "output_offset", number "output_length" with
            | Some offset, Some length when
                offset >= 0L
                && length >= 0L
                && offset <= int64 text.Length
                && length <= int64 text.Length - offset
                ->
                Ok(text.Substring(int offset, int length))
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

type ClientReader =
    { kind: PanelKind
      path: string
      request: string option
      data: ClientPanelData option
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
      references: CapturedContent list
      reader: ClientReader option
      readerVisible: bool }

    member this.model = this.modelChoice.value
    member this.effort = this.effortChoice.value

/// Record revisions determine freshness; first presentation determines live order.
module ConversationItems =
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

    let applyWithdrawals (items: Map<string, ClientItem>) =
        let targets =
            items
            |> Map.toSeq
            |> Seq.choose (fun (_, item) ->
                item.metadata
                |> Option.bind (fun metadata ->
                    match metadata.TryGetProperty "withdrawn_input" with
                    | true, value when value.ValueKind = JsonValueKind.String ->
                        value.GetString() |> Option.ofObj |> Option.map (fun id -> "input:" + id)
                    | _ -> None))
            |> Set.ofSeq

        items
        |> Map.map (fun id item ->
            if targets.Contains id then
                { item with
                    state = ItemState.Withdrawn }
            else
                item)

    let private applyIncluded included (items: Map<string, ClientItem>) =
        items
        |> Map.map (fun id item ->
            if
                item.kind = ItemKind.User
                && item.state = ItemState.Pending
                && Set.contains id included
            then
                { item with state = ItemState.Included }
            else
                item)

    let put (item: ClientItem) (view: Conversation) =
        let order =
            if view.items.ContainsKey item.id then
                view.displayOrder
            else
                (ordered view |> List.map _.id) @ [ item.id ]

        { view with
            items =
                let updated = view.items.Add(item.id, item)

                (if item.kind = ItemKind.User || item.metadata.IsSome then
                     applyWithdrawals updated
                 else
                     updated)
                |> applyIncluded view.includedInputs
            displayOrder = order }

    let remove ids (view: Conversation) =
        { view with
            items = view.items |> Map.filter (fun id _ -> not (Set.contains id ids))
            displayOrder = view.displayOrder |> List.filter (fun id -> not (Set.contains id ids)) }

    /// Merge a whole page once; existing display slots never move.
    let mergeHistory items (view: Conversation) =
        let updated =
            { view with
                items = applyWithdrawals items |> applyIncluded view.includedInputs }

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

[<RequireQualifiedAccess>]
type PanelField =
    | QuestionAnswer of question: string
    | Default of SettingField
    | Session of SettingField
    | Model
    | ReasoningEffort
    | GoalObjective
    | CapabilityQuery
    | SessionTitle
    | TokenBudget
    | ByteOffset of path: string
    | Query
    | SessionQuery
    | DirectoryFilter
    | Path
    | ReferenceQuery
    | Line

/// Interaction values belong to a navigation page, including when another page covers it.
type PanelViewState =
    { fields: Map<PanelField, TextEditor>
      listSelections: Map<PanelListKey, string>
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
        { fields = Map.empty
          listSelections = Map.empty
          expandedSessions = Set.empty
          focusedSessionId = None
          attentionOnly = false
          stateFilter = None
          fileSearch = ""
          fileSearchDirectory = "."
          showIgnored = false
          workspaceOptions = false
          staged = false }

    member this.editor field fallback =
        this.fields.TryFind field |> Option.defaultWith (fun () -> TextEditor fallback)

    member this.text field fallback = (this.editor field fallback).Text
    member this.queryText = this.text PanelField.Query ""
    member this.sessionQuery = this.text PanelField.SessionQuery ""
    member this.directoryFilter = this.text PanelField.DirectoryFilter ""
    member this.path = this.text PanelField.Path "."

type ClientPanel =
    { saveOnClose: bool
      view: PanelViewState
      viewIdentity: int64
      owner: string
      name: PanelKind
      request: string option
      data: ClientPanelData option
      tree: DirectoryTree
      searchSource: (string * string) option
      notice: string option }

    member this.viewPrefix = "page:" + string (this.viewIdentity: int64) + ":"
    member this.listViewKey(slot: PanelListSlot) = this.viewPrefix + slot.key

    member this.sessionPage = this.data |> Option.bind ClientPanelData.sessions

    member this.sessionRows =
        this.sessionPage
        |> Option.map (fun page ->
            page.entries
            |> List.map (fun entry -> entry.snapshot.session, entry)
            |> Map.ofList)
        |> Option.defaultValue Map.empty

    member this.gitStatus =
        this.data
        |> Option.bind ClientPanelData.workspace
        |> Option.bind (function
            | WorkspaceReply.GitStatus page -> Some page
            | _ -> None)

    member this.gitStatusEntries =
        this.gitStatus
        |> Option.map (fun page -> page.entries |> List.map (fun entry -> entry.path, entry) |> Map.ofList)
        |> Option.defaultValue Map.empty

module ClientPanel =
    let create owner name data =
        { saveOnClose = true
          view = PanelViewState.Empty
          viewIdentity = 0L
          owner = owner
          name = name
          request = None
          data = data
          tree = DirectoryTree.empty
          searchSource = None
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

            { panel with
                data = Some(ClientPanelData.Sessions { page with entries = entries }) }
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

            { panel with
                data = None
                searchSource = None
                tree =
                    { panel.tree with
                        root = if panel.tree.root = "" then page.path else panel.tree.root
                        pages = panel.tree.pages.Add(page.path, page) } }
        | Request.Workspace(_, { action = WorkspaceAction.GitStatus(_, cursor, _) }),
          ClientPanelData.Workspace(WorkspaceReply.GitStatus page) ->
            let previous =
                if cursor.IsSome then
                    panel.gitStatus |> Option.map _.entries |> Option.defaultValue []
                else
                    []

            { panel with
                data =
                    Some(
                        ClientPanelData.Workspace(
                            WorkspaceReply.GitStatus
                                { page with
                                    entries = previous @ page.entries }
                        )
                    ) }
        | Request.Workspace(_, { action = WorkspaceAction.Search(path, query, _, _, _) }),
          ClientPanelData.Workspace(WorkspaceReply.Search _) ->
            { panel with
                data = Some data
                searchSource = Some(query, path) }
        | _ -> { panel with data = Some data }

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
            | SettingField.ContextWindow -> string value.context_window
            | SettingField.MaxTokens -> string value.max_tokens
            | SettingField.ReasoningEffort -> defaultArg value.reasoning_effort ""
            | _ -> ""

    let savedField name settings =
        match name with
        | SettingField.LocalEnabled ->
            settings
            |> Option.map (fun value -> if value.local.saved_enabled then "true" else "false")
            |> Option.defaultValue ""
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
        | SettingField.LocalEnabled ->
            match value with
            | None -> Ok(SettingEdit.LocalEnabled None)
            | Some text ->
                match Boolean.TryParse text with
                | true, flag -> Ok(SettingEdit.LocalEnabled(Some flag))
                | _ -> Error "local.enabled must be true or false."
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

/// Local panel interaction state. The keyed model belongs to the client, not to a rendered widget.
type TerminalPanelModel =
    { defaultsDraft: ConfigurationDraft option
      fields: Map<PanelField, TextEditor>
      savedBrowsers: Map<PanelKind, ClientPanel>
      workspaceOwner: (string * string) option
      contextText: string
      contextId: string
      contextSelected: bool
      contextCode: string option
      selectedPartIndex: int option
      selectedSessionField: SettingField option
      selectedCall: string
      settingsScope: SettingsScope
      goalEdit: GoalEdit }

    member this.editor field fallback =
        this.fields.TryFind field |> Option.defaultWith (fun () -> TextEditor fallback)

    member this.text field fallback =
        this.fields.TryFind field |> Option.map _.Text |> Option.defaultValue fallback

    member this.defaultValues =
        this.defaultsDraft
        |> Option.map (fun draft ->
            draft.fields
            |> Seq.map (fun name -> name, this.text (PanelField.Default name) "")
            |> Map.ofSeq)
        |> Option.defaultValue Map.empty

    member this.referenceQuery = this.text PanelField.ReferenceQuery ""
    member this.lineValue = this.text PanelField.Line ""

[<RequireQualifiedAccess>]
type TerminalPanelAction =
    | SetField of PanelField * TextEditor
    | SetFieldText of PanelField * string
    | EditDefault of field: SettingField * editor: TextEditor * version: string
    | SelectDefaultField of field: SettingField * value: string * version: string
    | ReviewDefaults of version: string
    | DiscardDefaults
    | SelectList of PanelListKey * string
    | SetContext of id: string * text: string * selected: bool
    | SetCodeBlock of string option
    | SetPart of int option
    | SetAttentionOnly of bool
    | SetStateFilter of SessionRunState option
    | SetCall of string
    | SetSettingsScope of SettingsScope
    | SelectSessionField of SettingField * string
    | CancelGoalEdit
    | SetStaged of bool
    | SetWorkspaceOptions of bool
    | SetShowIgnored of bool
    | SetFocusedSession of string option
    | ToggleExpandedSession of string
    | SetFileSearch of query: string * directory: string

module TerminalPanelAction =
    let pageField =
        function
        | PanelField.Query
        | PanelField.SessionQuery
        | PanelField.DirectoryFilter
        | PanelField.Path -> true
        | _ -> false

    let isPage =
        function
        | TerminalPanelAction.SetField(field, _)
        | TerminalPanelAction.SetFieldText(field, _) -> pageField field
        | TerminalPanelAction.SelectList _
        | TerminalPanelAction.SetAttentionOnly _
        | TerminalPanelAction.SetStateFilter _
        | TerminalPanelAction.SetStaged _
        | TerminalPanelAction.SetWorkspaceOptions _
        | TerminalPanelAction.SetShowIgnored _
        | TerminalPanelAction.SetFocusedSession _
        | TerminalPanelAction.ToggleExpandedSession _
        | TerminalPanelAction.SetFileSearch _ -> true
        | _ -> false

module PanelViewState =
    let setText field value (model: PanelViewState) =
        let editor = model.editor field value

        { model with
            fields = model.fields.Add(field, if editor.Text = value then editor else editor.Replace value) }

    let update action (model: PanelViewState) =
        match action with
        | TerminalPanelAction.SetFieldText(field, value) when TerminalPanelAction.pageField field ->
            setText field value model
        | TerminalPanelAction.SetField(field, editor) when TerminalPanelAction.pageField field ->
            { model with
                fields = model.fields.Add(field, editor) }
        | TerminalPanelAction.SelectList(key, value) ->
            { model with
                listSelections = model.listSelections.Add(key, value) }
        | TerminalPanelAction.SetAttentionOnly value -> { model with attentionOnly = value }
        | TerminalPanelAction.SetStateFilter value -> { model with stateFilter = value }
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
        | TerminalPanelAction.SetFileSearch(query, directory) ->
            { model with
                fileSearch = query
                fileSearchDirectory = directory }

        | _ -> invalidArg "action" "This interaction belongs to the conversation model."

    let resetWorkspace (model: PanelViewState) =
        { model with
            listSelections = Map.empty
            fields = model.fields.Remove PanelField.Path
            fileSearch = ""
            fileSearchDirectory = "." }

module TerminalPanelModel =
    let empty =
        { defaultsDraft = None
          fields = Map.empty
          savedBrowsers = Map.empty
          workspaceOwner = None
          contextText = ""
          contextId = ""
          contextSelected = false
          contextCode = None
          selectedPartIndex = None
          selectedSessionField = None
          selectedCall = ""
          settingsScope = SettingsScope.Session
          goalEdit = GoalEdit.Viewing }

    let setText field value (model: TerminalPanelModel) =
        let editor = model.editor field value

        { model with
            fields = model.fields.Add(field, if editor.Text = value then editor else editor.Replace value) }

    let refreshDefaults settings (model: TerminalPanelModel) =
        { model with
            fields =
                model.fields
                |> Map.map (fun field editor ->
                    match field with
                    | PanelField.Default name when
                        model.defaultsDraft
                        |> Option.forall (fun draft -> not (draft.fields.Contains name))
                        ->
                        let value = SettingFields.savedField name (Some settings)
                        if editor.Text = value then editor else editor.Replace value
                    | _ -> editor) }

    let discardDefaults model =
        { model with
            defaultsDraft = None
            fields =
                model.fields
                |> Map.filter (fun field _ ->
                    match field with
                    | PanelField.Default _ -> false
                    | _ -> true) }

    let update action (model: TerminalPanelModel) =
        if TerminalPanelAction.isPage action then
            invalidArg "action" "Page interaction requires a page identity."

        match action with
        | TerminalPanelAction.SetFieldText(key, value) -> setText key value model
        | TerminalPanelAction.SetField(key, editor) ->
            { model with
                fields = model.fields.Add(key, editor) }
        | TerminalPanelAction.EditDefault(name, editor, version) ->
            { model with
                fields = model.fields.Add(PanelField.Default name, editor)
                defaultsDraft = Some(ConfigurationDraft.set version name model.defaultsDraft) }
        | TerminalPanelAction.SelectDefaultField(name, value, version) ->
            let model =
                if model.fields.ContainsKey(PanelField.Default name) then
                    model
                else
                    setText (PanelField.Default name) value model

            let draft = ConfigurationDraft.set version name model.defaultsDraft

            { model with
                defaultsDraft = Some { draft with selectedField = Some name } }
        | TerminalPanelAction.ReviewDefaults version ->
            { model with
                defaultsDraft =
                    model.defaultsDraft
                    |> Option.map (fun draft -> { draft with version = version }) }
        | TerminalPanelAction.DiscardDefaults -> discardDefaults model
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
        | TerminalPanelAction.SetCall value -> { model with selectedCall = value }
        | TerminalPanelAction.SetSettingsScope value -> { model with settingsScope = value }
        | TerminalPanelAction.SelectSessionField(name, value) ->
            { setText (PanelField.Session name) value model with
                selectedSessionField = Some name }
        | TerminalPanelAction.CancelGoalEdit ->
            { model with
                goalEdit = GoalEdit.Viewing }
        | _ -> invalidArg "action" "Page interaction requires a page identity."

    let private resetWorkspace owner model =
        { model with
            workspaceOwner = Some owner
            savedBrowsers = model.savedBrowsers.Remove(PanelKind.Files).Remove(PanelKind.Changes) }

    let ensureWorkspace owner model =
        if model.workspaceOwner = Some owner then
            model
        else
            resetWorkspace owner model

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
type PendingPurpose =
    | Message of MessageOrigin
    | ContentBytes of ContentReadTarget
    | Capture of draft: (EditorKey * int64 * int * int) option
    | SettingsRead of panel: PanelKind
    | Configuration
    | SessionMetadata
    | Search
    | Detail
    | Goal
    | Operation

    member this.operation ordinary =
        match this with
        | PendingPurpose.Message _ -> ClientOperation.Message
        | PendingPurpose.ContentBytes _ -> ClientOperation.ContentBytes
        | PendingPurpose.Capture _ -> (ClientOperation.Workspace WorkspaceOperation.Capture)
        | PendingPurpose.SettingsRead _ -> (ClientOperation.Settings SettingsOperation.Get)
        | PendingPurpose.Configuration -> ClientOperation.Configuration
        | PendingPurpose.SessionMetadata -> ClientOperation.SessionMetadata
        | PendingPurpose.Search -> ClientOperation.Search
        | PendingPurpose.Detail -> ClientOperation.Detail
        | PendingPurpose.Goal -> ClientOperation.Goal
        | PendingPurpose.Operation -> ordinary

type PendingRequest =
    {
        target: string
        view: int64 option
        purpose: PendingPurpose
        /// Latest request for this operation and source; older receipts still retire independently.
        current: bool
        request: Request
    }

    member this.operation = this.purpose.operation (ClientOperation.ofRequest this.request)

    member this.messageOrigin =
        match this.purpose with
        | PendingPurpose.Message origin -> origin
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
        match this.request, this.purpose with
        | Request.ReadHistory(_, { view = HistoryReadView.ContentBytes(digest, range) }),
          PendingPurpose.ContentBytes target -> Some(target, digest, range)
        | _ -> None

    member this.referenceDraft =
        match this.purpose with
        | PendingPurpose.Capture draft -> draft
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

[<RequireQualifiedAccess>]
type NavigationFrame =
    | Panel of owner: string * panel: int64 * focus: ClientFocus
    | Settings of owner: string * panel: int64 option * focus: ClientFocus

module NavigationFrame =
    let panelReturn =
        function
        | NavigationFrame.Panel(owner, panel, focus) :: _ -> Some(owner, panel, focus)
        | _ -> None

    let settingsReturn frames =
        match
            frames
            |> List.skipWhile (function
                | NavigationFrame.Panel _ -> true
                | _ -> false)
        with
        | NavigationFrame.Settings(owner, panel, focus) :: rest -> Some(owner, panel, focus, rest)
        | _ -> None

    let panels =
        function
        | NavigationFrame.Panel(_, panel, _) -> [ panel ]
        | NavigationFrame.Settings(_, panel, _) -> Option.toList panel

type TerminalInteractionState =
    { preferences: ClientPreferences
      clipboardPending: (string * string * (ReaderKey * TranscriptState) option) option
      preferencesPending: string option
      preferencesNotice: string option
      preferenceAction: KeyActionId
      terminal: UiInteractionState
      editors: Map<EditorKey, TextEditor>
      completions: Map<EditorKey, CommandCompletion>
      readers: Map<ReaderKey, TranscriptState>
      historyPositions: Map<EditorKey, string array * int>
      shellHistory: Map<string, string list>
      lastReadingRegion: Map<string, FocusRegion>
      unreadConversations: Set<string>
      navigation: NavigationFrame list
      preferencesDraft: ClientPreferences option
      panelOrigin: ClientFocus option
      browserFocus: Map<string * PanelKind, ClientFocus>
      searchReturn: (string * int64 * TranscriptBookmark * Set<string>) option
      referenceOrigin: (string * int) option }

    member this.panelReturn = NavigationFrame.panelReturn this.navigation

module TerminalInteractionState =
    let empty =
        { preferences = ClientPreferences.defaults
          clipboardPending = None
          preferencesPending = None
          preferencesNotice = None
          preferenceAction = KeyActionId.ApplicationNextRegion
          terminal = UiInteractionState.Empty
          editors = Map.empty
          completions = Map.empty
          readers = Map.empty
          historyPositions = Map.empty
          shellHistory = Map.empty
          lastReadingRegion = Map.empty
          unreadConversations = Set.empty
          navigation = []
          preferencesDraft = None
          panelOrigin = None
          browserFocus = Map.empty
          searchReturn = None
          referenceOrigin = None }

type ClientSnapshot =
    { selected: string
      requestPrefix: string
      requestSequence: int64
      workdir: string
      machineName: string
      conversations: Map<string, Conversation>
      sessionInstance: string option
      host: HostSnapshot option
      sessions: Map<string, SessionSnapshot>
      calls: Map<string, CallSnapshot>
      pending: Map<string, PendingRequest>
      queued: Map<string, QueuedMessage list>
      messageOrder: string list
      submittedDrafts: Map<string, SubmittedDraft>
      recoveredDrafts: Map<string, RecoveredDraft>
      retainedNewerDrafts: Map<string, RetainedNewerDraft>
      metadataRefresh: string list
      shellInputs: Map<string, string>
      recordProgress: Map<string * RetainedEntry * RecordField, int64 * ClientText>
      pendingCopy: PendingCopy option
      conversationDefaults: SettingsSnapshot option
      capabilities: Map<string, CapabilityView>
      workView: ClientWorkView
      viewSequence: int64
      panels: Map<int64, ClientPanel>
      settingsView: int64
      activePanel: int64 option
      panelModels: Map<string, TerminalPanelModel>
      interaction: TerminalInteractionState
      connected: bool
      feedback: ClientFeedback
      attention: Set<string> }

    member this.notice = this.feedback.notice
    member this.panel = this.activePanel |> Option.bind this.panels.TryFind
    member this.settings = this.panels[this.settingsView]

[<RequireQualifiedAccess>]
type ClientAction =
    | FromPage of page: int64 * actions: ClientAction list
    | AnswerQuestion of session: string * question: string * text: string
    | UpdateDirectory of page: int64 * action: DirectoryAction
    | NewSession of string
    | SelectSession of string
    | VisitSession of session: string * destination: ClientAction
    | OpenPanel of PanelKind
    | OpenAttention
    | OpenCall of string
    | OpenEvidence of RecordId
    | SetEditor of key: EditorKey * editor: TextEditor
    | SearchReferences of target: string
    | BrowseInput of direction: int
    | SubmitComposer
    | RefreshLayout
    | SetReader of key: ReaderKey * reader: TranscriptState
    | SetCompletion of key: EditorKey * completion: CommandCompletion
    | LoadPreferences of Result<ClientPreferences, string>
    | EditPreferences of ClientPreferences option
    | SelectPreferenceAction of KeyActionId
    | ReadingRegionChanged of FocusRegion
    | RevealSearchResult of HistoryTarget
    | ReturnToSearch
    | InsertComposerText of string
    | UpdatePage of page: int64 * action: TerminalPanelAction
    | UpdatePanel of target: string * TerminalPanelAction
    | ClosePanel
    | RestorePanel of int64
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
    | BeginGoalEdit
    | ReviewGoalEdit
    | ApplyGoalEdit
    | QuerySessions of SessionsQuery
    | QueryWorkspace of WorkspaceRequest
    | QuerySettings of SettingsRequest
    | QueryHistory of purpose: PendingPurpose * request: HistoryRead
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
    | RemoveReference of string
    | CopyLatest
    | CopySelection of readerKey: ReaderKey
    | CopyItem of displayId: string * content: CopyContent
    | Copy of string
    | ValidationFailed of action: ClientOperation * text: string
    | Notice of string
    | Progress of string
    | DismissNotice
    | ChangePreferences of ClientPreferences * persist: bool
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
    | PreferencesSaved of operation: string * Result<unit, string>
    | ShellOutput of target: string * id: string * text: string
    | ShellFinished of target: string * id: string * share: bool * result: ShellResult
    | GitBranchRead of target: string * id: string * directory: string * branch: string option

[<RequireQualifiedAccess>]
type ClientEffect =
    | DelayReferenceSearch of target: string * editorKey: EditorKey * version: int64 * query: string
    | SavePreferences of operation: string * ClientPreferences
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
        let active =
            state.activePanel
            |> Option.orElseWith (fun () ->
                if state.workView = ClientWorkView.Settings then
                    Some state.settingsView
                else
                    None)

        active = Some id
        && (state.panels.TryFind id
            |> Option.exists (fun panel -> panel.owner = state.selected))

    let update id transform (state: ClientSnapshot) =
        { state with
            panels = state.panels |> Map.change id (Option.map transform) }

    let private openWith reuse name data (state: ClientSnapshot) =
        let id = state.viewSequence + 1L

        let model =
            state.panelModels.TryFind state.selected
            |> Option.defaultValue TerminalPanelModel.empty

        let panel =
            (if reuse then model.savedBrowsers.TryFind name else None)
            |> Option.defaultWith (fun () ->
                { ClientPanel.create state.selected name data with
                    viewIdentity = id
                    saveOnClose = reuse })

        { state with
            viewSequence = id
            activePanel = Some id
            panels = state.panels.Add(id, panel)
            panelModels =
                state.panelModels.Add(
                    state.selected,
                    { model with
                        savedBrowsers =
                            if reuse then
                                model.savedBrowsers.Remove name
                            else
                                model.savedBrowsers }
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
        |> Option.bind state.panels.TryFind
        |> Option.filter (fun panel -> panel.request = Some id)

    let reply (pending: PendingRequest) id transform state =
        match pending.view with
        | Some view -> update view (fun panel -> if panel.request = Some id then transform panel else panel) state
        | None -> state

    let retain (state: ClientSnapshot) =
        let live =
            [ yield state.settingsView
              yield! Option.toList state.activePanel
              yield! state.interaction.navigation |> List.collect NavigationFrame.panels
              match state.interaction.searchReturn with
              | Some(_, id, _, _) -> yield id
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
            (state.panelModels, dismissed)
            ||> Map.fold (fun models _ panel ->
                if
                    panel.saveOnClose
                    && TerminalLayout.isBrowser panel.name
                    && not (owners.Contains(panel.owner, panel.name))
                then
                    let model =
                        models.TryFind panel.owner |> Option.defaultValue TerminalPanelModel.empty

                    models.Add(
                        panel.owner,
                        { model with
                            savedBrowsers = model.savedBrowsers.Add(panel.name, { panel with request = None }) }
                    )
                else
                    models)

        let view = state.interaction.terminal.View

        let prefixes =
            seq {
                yield! retained |> Map.values

                for model in models |> Map.values do
                    yield! model.savedBrowsers |> Map.values
            }
            |> Seq.map _.viewPrefix
            |> Set.ofSeq

        let keep (key: string) _ =
            not (key.StartsWith("page:", StringComparison.Ordinal))
            || prefixes
               |> Set.exists (fun prefix -> key.StartsWith(prefix, StringComparison.Ordinal))

        { state with
            panelModels = models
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
      slash: string option
      action: ClientAction }

    member this.binding =
        match this.action with
        | ClientAction.NewSession _ -> Some KeyActionId.ApplicationNew
        | ClientAction.OpenPanel PanelKind.Sessions -> Some KeyActionId.ApplicationSessions
        | ClientAction.OpenPanel PanelKind.Search -> Some KeyActionId.ApplicationSearch
        | ClientAction.OpenPanel PanelKind.Model -> Some KeyActionId.ApplicationModel
        | ClientAction.CopyLatest -> Some KeyActionId.ApplicationCopy
        | ClientAction.OpenSettings -> Some KeyActionId.ApplicationSettings
        | ClientAction.OpenPanel PanelKind.Help -> Some KeyActionId.ApplicationHelp
        | ClientAction.Quit -> Some KeyActionId.ApplicationQuit
        | _ -> None

module ClientCommands =
    let registry =
        [ { name = "New session"
            purpose = "Start a new conversation; keep history and running work"
            slash = Some "/clear"
            action = ClientAction.NewSession "" }
          { name = "Sessions"
            purpose = "Find a root or child conversation"
            slash = Some "/sessions"
            action = ClientAction.OpenPanel PanelKind.Sessions }
          { name = "Rename session"
            purpose = "Give the current Session a title"
            slash = Some "/rename"
            action = ClientAction.OpenPanel PanelKind.Rename }
          { name = "Workspace"
            purpose = "Open the last inspected file or browse files"
            slash = None
            action = ClientAction.OpenWorkspace }
          { name = "Files"
            purpose = "Browse workspace files"
            slash = None
            action = ClientAction.OpenPanel PanelKind.Files }
          { name = "Changes"
            purpose = "Review Git changes"
            slash = Some "/diff"
            action = ClientAction.OpenPanel PanelKind.Changes }
          { name = "Status"
            purpose = "Inspect current Session, connection, model, and usage"
            slash = Some "/status"
            action = ClientAction.OpenPanel PanelKind.Status }
          { name = "Answer question"
            purpose = "Choose an answer or enter your own text"
            slash = None
            action = ClientAction.OpenPanel PanelKind.Question }
          { name = "Tools and access"
            purpose = "Inspect selected tools, availability, and access"
            slash = Some "/tools"
            action = ClientAction.OpenPanel PanelKind.Tools }
          { name = "Warnings"
            purpose = "Inspect unresolved notices and failures"
            slash = Some "/warnings"
            action = ClientAction.OpenPanel PanelKind.Notice }
          { name = "Search"
            purpose = "Find messages in this conversation"
            slash = Some "/search"
            action = ClientAction.OpenPanel PanelKind.Search }
          { name = "Model"
            purpose = "Choose model and reasoning effort"
            slash = Some "/model"
            action = ClientAction.OpenPanel PanelKind.Model }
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
            action = ClientAction.OpenPanel PanelKind.Pause }
          { name = "Resume"
            purpose = "Continue paused agent work"
            slash = None
            action = ClientAction.OpenPanel PanelKind.Resume }
          { name = "Stop"
            purpose = "Cancel agent execution"
            slash = None
            action = ClientAction.OpenPanel PanelKind.Cancel }
          { name = "Close session"
            purpose = "End this Session"
            slash = None
            action = ClientAction.OpenPanel PanelKind.Close }
          { name = "Goal"
            purpose = "Set or clear automatic continuation"
            slash = Some "/goal"
            action = ClientAction.OpenPanel PanelKind.Goal }
          { name = "Budget"
            purpose = "Set the Session token budget"
            slash = None
            action = ClientAction.OpenPanel PanelKind.Budget }
          { name = "Compact context"
            purpose = "Summarize model context"
            slash = Some "/compact"
            action = ClientAction.OpenPanel PanelKind.Compact }
          { name = "Help"
            purpose = "Keys and interaction guidance"
            slash = Some "/help"
            action = ClientAction.OpenPanel PanelKind.Help }
          { name = "Quit agent"
            purpose = "Stop this agent and all its Sessions"
            slash = Some "/quit-agent"
            action = ClientAction.QuitAgent }
          { name = "Quit"
            purpose = "Leave this client; host lifetime depends on launch mode"
            slash = Some "/quit"
            action = ClientAction.Quit } ]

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
                        | None -> "Leave this client; host lifetime is unavailable" })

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
