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

type ClientItem =
    { id: string
      kind: string
      label: string
      textContent: ClientText
      source: ClientItemSource
      state: string
      call: string option
      turn: string option

      record: string option
      arguments: string option
      parts: HistoryPart list
      availability: string option
      partCount: int64 option
      fullText: Map<string, string>
      contentSlices: Map<int, ContentSlice>
      metadata: JsonElement option }

    member this.text = ClientText.materialize this.textContent

    member this.recordPosition =
        match this.source with
        | ClientItemSource.Record position -> Some position
        | _ -> None

module ClientItem =
    let isShell (item: ClientItem) =
        item.kind = "shell"
        || (item.kind = "context"
            && item.metadata
               |> Option.exists (fun metadata -> ClientJson.field "output_offset" metadata |> Option.isSome))

    /// Output coordinates count UTF-16 characters in the complete sourced message.
    let outputText (item: ClientItem) (text: string) =
        if item.kind = "shell" then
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
        let text = item.fullText.TryFind "text" |> Option.defaultValue item.text

        if isShell item then
            outputText item text |> Result.defaultValue unavailable
        else
            text

type CapturedReference =
    { token: string
      label: string
      source: CapturedContent }

[<RequireQualifiedAccess>]
type ClientPanelData =
    | History of HistoryPage
    | Settings of SettingsSnapshot
    | Workspace of WorkspaceReply
    | Sessions of SessionPage
    | WorkspaceText of WorkspaceText

module ClientPanelData =
    let sessions =
        function
        | ClientPanelData.Sessions data -> Some data
        | ClientPanelData.History _ -> None
        | ClientPanelData.Workspace _
        | ClientPanelData.Settings _
        | ClientPanelData.WorkspaceText _ -> None

    let settings =
        function
        | ClientPanelData.Settings value -> Some value
        | _ -> None

    let workspaceText =
        function
        | ClientPanelData.WorkspaceText page -> Some page
        | ClientPanelData.History _ -> None
        | ClientPanelData.Workspace _
        | ClientPanelData.Settings _
        | ClientPanelData.Sessions _ -> None

    let workspace =
        function
        | ClientPanelData.Workspace reply -> Some reply
        | _ -> None

    let ofWorkspace reply =
        match WorkspaceReply.text reply with
        | Some page -> ClientPanelData.WorkspaceText page
        | None -> ClientPanelData.Workspace reply

type ClientReader =
    { kind: string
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
                { item with state = "withdrawn" }
            else
                item)

    let private applyIncluded included (items: Map<string, ClientItem>) =
        items
        |> Map.map (fun id item ->
            if item.kind = "user" && item.state = "pending" && Set.contains id included then
                { item with state = "included" }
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

                (if item.kind = "user" || item.metadata.IsSome then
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

type ClientPanel =
    { name: string
      request: string option
      data: ClientPanelData option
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

/// Saved-default edits retain the version the user reviewed, independent of later replies.
type ConfigurationDraft =
    { version: string
      values: Map<string, string>
      selectedField: string option }

module ConfigurationDraft =
    let private edit name (draft: string) =
        let value = if draft = "" then None else Some draft

        let integer create =
            match value with
            | None -> Ok(create None)
            | Some text ->
                match
                    Int64.TryParse(text, Globalization.NumberStyles.Integer, Globalization.CultureInfo.InvariantCulture)
                with
                | true, number -> Ok(create (Some number))
                | _ -> Error(name + " must be an integer.")

        match name with
        | "kind" -> Ok(SettingEdit.Kind value)
        | "model" -> Ok(SettingEdit.Model value)
        | "base_url" -> Ok(SettingEdit.BaseUrl value)
        | "key_env" -> Ok(SettingEdit.KeyEnvironment value)
        | "auth_file" -> Ok(SettingEdit.AuthFile value)
        | "reasoning_effort" -> Ok(SettingEdit.ReasoningEffort value)
        | "local.root" -> Ok(SettingEdit.LocalRoot value)
        | "context_window" -> integer SettingEdit.ContextWindow
        | "max_tokens" -> integer SettingEdit.MaxTokens
        | "local.enabled" ->
            match value with
            | None -> Ok(SettingEdit.LocalEnabled None)
            | Some text ->
                match Boolean.TryParse text with
                | true, flag -> Ok(SettingEdit.LocalEnabled(Some flag))
                | _ -> Error "local.enabled must be true or false."
        | _ -> Error "Unknown setting."

    let set version name value draft =
        let draft =
            defaultArg
                draft
                { version = version
                  values = Map.empty
                  selectedField = None }

        { draft with
            values = draft.values.Add(name, value) }

    let request draft =
        if String.IsNullOrEmpty draft.version then
            Error "Load configuration before editing defaults."
        elif draft.values.IsEmpty then
            Error "No settings were supplied."
        else
            (Ok [], Map.toList draft.values)
            ||> List.fold (fun result (name, value) ->
                result
                |> Result.bind (fun edits -> edit name value |> Result.map (fun edit -> edit :: edits)))
            |> Result.map (fun edits -> SettingsRequest.SetDefaults(draft.version, List.rev edits))

/// Local panel interaction state. The keyed model belongs to the client, not to a rendered widget.
type TerminalPanelModel =
    { defaultsDraft: ConfigurationDraft option
      fieldDrafts: Map<string * string * string * string, string>
      listSelections: Map<string, string>
      browserData: Map<string, WorkspaceReply>
      browserScrolls: Map<string, int>
      sessionRows: Map<string, SessionListEntry>
      expandedSessions: Set<string>
      directories: Map<string, DirectoryEntry list * string>
      gitStatusEntries: Map<string, GitStatusEntry>
      expandedDirectories: Set<string>
      directoryRoot: string
      workspaceOwner: string
      directoryRequests: Map<string * string, string> // Owning panel name and directory path to request identity.
      focusedSessionId: string option
      gitStatusCursor: string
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
      selectedSessionField: string
      lineValue: string
      selectedCall: string
      settingsScope: string
      goalEdit: GoalEdit }

[<RequireQualifiedAccess>]
type TerminalPanelAction =
    | SetDraft of (string * string * string * string) * string
    | EditDefault of field: string * value: string * version: string
    | SelectDefaultField of field: string * value: string * version: string
    | ReviewDefaults of version: string
    | DiscardDefaults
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
    | SelectSessionField of (string * string * string * string) * string * string
    | CancelGoalEdit
    | SetStaged of bool
    | SetWorkspaceOptions of bool
    | SetShowIgnored of bool
    | SetFocusedSession of string option
    | ToggleExpandedSession of string
    | ClearSessions
    | ExpandDirectory of string
    | CollapseDirectory of string
    | ClearDirectories
    | SetDirectoryRoot of string
    | SetFileSearch of query: string * directory: string

module TerminalPanelModel =
    let empty =
        { defaultsDraft = None
          fieldDrafts = Map.empty
          listSelections = Map.empty
          browserData = Map.empty
          browserScrolls = Map.empty
          sessionRows = Map.empty
          expandedSessions = Set.empty
          directories = Map.empty
          gitStatusEntries = Map.empty
          expandedDirectories = Set.empty
          directoryRoot = ""
          workspaceOwner = ""
          directoryRequests = Map.empty
          focusedSessionId = None
          gitStatusCursor = ""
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
          selectedSessionField = ""
          lineValue = ""
          selectedCall = ""
          settingsScope = "Session"
          goalEdit = GoalEdit.Viewing }

    let update action model =
        match action with
        | TerminalPanelAction.SetDraft(key, value) ->
            { model with
                fieldDrafts = model.fieldDrafts.Add(key, value) }
        | TerminalPanelAction.EditDefault(name, value, version) ->
            { model with
                defaultsDraft = Some(ConfigurationDraft.set version name value model.defaultsDraft) }
        | TerminalPanelAction.SelectDefaultField(name, value, version) ->
            let value =
                model.defaultsDraft
                |> Option.bind (fun draft -> draft.values.TryFind name)
                |> Option.defaultValue value

            let draft = ConfigurationDraft.set version name value model.defaultsDraft

            { model with
                defaultsDraft = Some { draft with selectedField = Some name } }
        | TerminalPanelAction.ReviewDefaults version ->
            { model with
                defaultsDraft =
                    model.defaultsDraft
                    |> Option.map (fun draft -> { draft with version = version }) }
        | TerminalPanelAction.DiscardDefaults -> { model with defaultsDraft = None }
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
        | TerminalPanelAction.SetSettingsScope value -> { model with settingsScope = value }
        | TerminalPanelAction.SelectSessionField(key, name, value) ->
            { model with
                selectedSessionField = name
                fieldDrafts = model.fieldDrafts.Add(key, value) }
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
        | TerminalPanelAction.ClearSessions -> { model with sessionRows = Map.empty }
        | TerminalPanelAction.ExpandDirectory path ->
            { model with
                expandedDirectories = model.expandedDirectories.Add path
                directories = model.directories.Remove path }
        | TerminalPanelAction.CollapseDirectory path ->
            { model with
                expandedDirectories = model.expandedDirectories.Remove path }
        | TerminalPanelAction.ClearDirectories -> { model with directories = Map.empty }
        | TerminalPanelAction.SetDirectoryRoot path -> { model with directoryRoot = path }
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
            expandedDirectories = Set.empty
            directoryRoot = ""
            directoryRequests = Map.empty
            gitStatusCursor = ""
            path = "."
            fileSearch = ""
            fileSearchDirectory = "."
            fileSearchResult = None }

    let ensureWorkspace owner model =
        if model.workspaceOwner = owner then
            model
        else
            resetWorkspace owner model

    /// Called once for an accepted response. Paging intent belongs to its request.
    let applyResponse panelName request data model =
        let model =
            match panelName, data with
            | Some("files" | "changes" as name),
              ClientPanelData.Workspace((WorkspaceReply.List _ | WorkspaceReply.Search _ | WorkspaceReply.GitStatus _) as reply) ->
                { model with
                    browserData = model.browserData.Add(name, reply) }
            | _ -> model

        match request, data with
        | Request.Sessions(_, query), ClientPanelData.Sessions data when panelName = Some "sessions" ->
            let previous = if query.cursor.IsSome then model.sessionRows else Map.empty

            let rows =
                (previous, data.entries)
                ||> List.fold (fun current item -> current.Add(item.snapshot.session, item))

            { model with sessionRows = rows }
        | Request.Workspace(_, { action = WorkspaceAction.List(_, cursor, _, _) }),
          ClientPanelData.Workspace(WorkspaceReply.List page) ->
            let previous =
                if cursor.IsSome then
                    model.directories.TryFind page.path |> Option.map fst |> Option.defaultValue []
                else
                    []

            let items = previous @ page.items |> List.distinctBy _.path

            { model with
                directoryRoot =
                    if model.directoryRoot = "" then
                        page.path
                    else
                        model.directoryRoot
                directories = model.directories.Add(page.path, (items, defaultArg page.cursor "")) }
        | Request.Workspace(_, { action = WorkspaceAction.GitStatus(_, cursor, _) }),
          ClientPanelData.Workspace(WorkspaceReply.GitStatus page) ->
            let previous = if cursor.IsSome then model.gitStatusEntries else Map.empty

            let entries =
                (previous, page.entries)
                ||> List.fold (fun current item -> current.Add(item.path, item))

            { model with
                gitStatusEntries = entries
                gitStatusCursor = defaultArg page.cursor "" }
        | Request.Workspace(_, { action = WorkspaceAction.Search(path, query, _, _, _) }),
          ClientPanelData.Workspace(WorkspaceReply.Search _) ->
            { model with
                fileSearchResult = Some(query, path) }
        | _ -> model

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
    | SettingsRead of panel: string
    | Operation of string

    member this.operation =
        match this with
        | PendingPurpose.RecordText _ -> "record_text"
        | PendingPurpose.ContentBytes _ -> "content_bytes"
        | PendingPurpose.Capture _ -> "capture"
        | PendingPurpose.SettingsRead _ -> "get"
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
      entries: CapabilityEntry list
      cursor: string option
      version: string
      sessionId: string
      status: string
      notice: string option }

/// Focus and reading state are client values, independent of rendered controls.
type ClientFocus = { key: string option; region: string }

[<RequireQualifiedAccess>]
type NavigationFrame =
    | Panel of owner: string * panel: ClientPanel * focus: ClientFocus
    | Settings of owner: string * panel: ClientPanel option * focus: ClientFocus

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

    let map transform =
        function
        | NavigationFrame.Panel(owner, panel, focus) -> NavigationFrame.Panel(owner, transform owner panel, focus)
        | NavigationFrame.Settings(owner, panel, focus) ->
            NavigationFrame.Settings(owner, panel |> Option.map (transform owner), focus)

    let panels =
        function
        | NavigationFrame.Panel(owner, panel, _) -> [ owner, panel ]
        | NavigationFrame.Settings(owner, panel, _) -> panel |> Option.toList |> List.map (fun panel -> owner, panel)

type TerminalInteractionState =
    { preferences: ClientPreferences
      clipboardPending: (string * string * (string * TranscriptState) option) option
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
      navigation: NavigationFrame list
      preferencesDraft: ClientPreferences option
      panelOrigin: ClientFocus option
      browserFocus: Map<string * string, ClientFocus>
      searchReturn: (string * ClientPanel * TranscriptBookmark * Set<string>) option
      referenceOrigin: (string * int) option }

    member this.panelReturn = NavigationFrame.panelReturn this.navigation

module TerminalInteractionState =
    let empty =
        { preferences = ClientPreferences.defaults
          clipboardPending = None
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
      queued: Map<string, Message list>
      messageOrder: string list
      submittedDrafts: Map<string, SubmittedDraft>
      recoveredDrafts: Map<string, RecoveredDraft>
      retainedNewerDrafts: Map<string, RetainedNewerDraft>
      metadataRefresh: string list
      shellInputs: Map<string, string>
      recordProgress: Map<string * string * string * string, int64 * ClientText>
      pendingCopy: (string * string * string * string) option
      conversationDefaults: SettingsSnapshot option
      capabilities: Map<string, CapabilityView>
      workView: ClientWorkView
      settings: ClientPanel
      panel: ClientPanel option
      panelModels: Map<string, TerminalPanelModel>
      interaction: TerminalInteractionState
      connected: bool
      feedback: ClientFeedback
      attention: Set<string> }

    member this.notice = this.feedback.notice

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
    | SetPanelEditor of key: (string * string * string * string) * editor: TextEditor
    | SetCompletion of key: string * completion: CommandCompletion
    | LoadPreferences of Result<ClientPreferences, string>
    | EditPreferences of ClientPreferences option
    | SelectPreferenceAction of string
    | ReadingRegionChanged of string
    | RevealSearchResult of string
    | ReturnToSearch
    | InsertComposerText of string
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
    | QueryWorkspace of WorkspaceRequest
    | QuerySettings of SettingsRequest
    | QueryHistory of operation: string * request: HistoryRead
    | QueryConfiguration
    | ApplyDefaults
    | SendRequest of operation: string * request: Request
    | SendControl of ControlRequest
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
    | ValidationFailed of action: string * text: string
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
    | ReferenceSearchDue of target: string * editorKey: string * version: int64 * query: string
    | ClipboardStarted of operation: string * target: string * selection: (string * TranscriptState) option
    | ClipboardFinished of operation: string * target: string * result: Result<unit, string>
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
    | QuitAgent

/// Finds the owner of a query, including panels temporarily covered by navigation.
module internal ClientPanels =
    let configurationNames = [ "settings"; "model"; "setup" ]

    let map transform (state: ClientSnapshot) =
        { state with
            panel = state.panel |> Option.map (transform state.selected)
            settings = transform state.selected state.settings
            interaction =
                { state.interaction with
                    navigation = state.interaction.navigation |> List.map (NavigationFrame.map transform)
                    searchReturn =
                        state.interaction.searchReturn
                        |> Option.map (fun (owner, panel, bookmark, expanded) ->
                            owner, transform owner panel, bookmark, expanded) } }

    let mapConfiguration transform state =
        map
            (fun target panel ->
                if List.contains panel.name configurationNames then
                    transform target panel
                else
                    panel)
            state

    let forTarget target (state: ClientSnapshot) =
        [ if target = state.selected then
              yield! state.panel |> Option.toList
              yield state.settings
          for owner, panel in state.interaction.navigation |> List.collect NavigationFrame.panels do
              if owner = target then
                  yield panel
          match state.interaction.searchReturn with
          | Some(owner, panel, _, _) when owner = target -> yield panel
          | _ -> () ]

    let pending target id state =
        forTarget target state |> List.tryFind (fun panel -> panel.request = Some id)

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
