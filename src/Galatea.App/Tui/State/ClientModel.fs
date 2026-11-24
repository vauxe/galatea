namespace Galatea.Tui

open Galatea.App.Common
open System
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
type ModelStep =
    | Inactive
    | Streaming of after: string option

/// The messages and tasks read for one Session, with its streaming model step.
type SessionRecords =
    { messages: Map<string, MessageSnapshot>
      tasks: Map<string, TaskSnapshot>
      liveTasks: Set<string>
      step: ModelStep
      timeline: Lazy<MessageSnapshot list * Set<string> * MessageSnapshot list>
      issuingTurns: Lazy<Map<string, MessageSnapshot> * Map<string, MessageSnapshot>>
      position: int64 }

module SessionRecords =
    let private timeline (messages: Map<string, MessageSnapshot>) =
        let attached, queued =
            messages
            |> Map.values
            |> List.ofSeq
            |> List.partition (fun message -> not message.queued)

        let parents = attached |> List.choose _.parent |> Set.ofList

        let ancestry =
            System.Collections.Generic.Dictionary<string, bool>(StringComparer.Ordinal)

        let parentOf (message: MessageSnapshot) =
            message.parent
            |> Option.bind messages.TryFind
            |> Option.filter (fun parent -> not parent.queued)

        let rec walk (message: MessageSnapshot) acc =
            if ancestry.TryAdd(message.id, true) then
                let acc = message :: acc

                match parentOf message with
                | Some parent -> walk parent acc
                | None -> acc
            else
                acc

        // Sequence orders arrivals. Parent links order the path even when earlier input was attached later.
        let path =
            attached
            |> List.fold
                (fun latest message ->
                    if parents.Contains message.id then
                        latest
                    else
                        match latest with
                        | Some prior when (prior.sequence, prior.id) >= (message.sequence, message.id) -> latest
                        | _ -> Some message)
                None
            |> Option.map (fun tip -> walk tip [])
            |> Option.defaultValue []

        let onPath = path |> List.map _.id |> Set.ofList

        let rec joinsPath (message: MessageSnapshot) seen =
            match ancestry.TryGetValue message.id with
            | true, reachesPath -> reachesPath, seen
            | _ ->
                ancestry[message.id] <- false

                match parentOf message with
                | Some parent -> joinsPath parent (message.id :: seen)
                | None -> false, message.id :: seen

        let abandoned, detached =
            ((Set.empty, []), attached)
            ||> List.fold (fun (abandoned, detached) message ->
                if onPath.Contains message.id then
                    abandoned, detached
                else
                    let reachesPath, seen = joinsPath message []

                    for id in seen do
                        ancestry[id] <- reachesPath

                    if reachesPath then
                        Set.add message.id abandoned, detached
                    else
                        abandoned, message :: detached)

        let rec merge (path: MessageSnapshot list) (detached: MessageSnapshot list) acc =
            match path, detached with
            | next :: _, earlier :: rest when earlier.sequence < next.sequence -> merge path rest (earlier :: acc)
            | next :: rest, _ -> merge rest detached (next :: acc)
            | [], remaining -> List.rev acc @ remaining

        let order (message: MessageSnapshot) = message.sequence, message.id
        let chain = merge path (List.sortBy order detached) [] @ List.sortBy order queued

        path, abandoned, chain

    let private issuingTurns (chain: MessageSnapshot list) =
        let mutable assistant = None
        let mutable calls = Map.empty
        let mutable tasks = Map.empty

        for message in chain do
            match message.body with
            | MessageContent.Assistant(_, _, toolCalls) ->
                assistant <- Some message

                for call in toolCalls do
                    calls <- Map.add call.id message calls
            | MessageContent.Result(call, ToolReply.Started task) ->
                match calls.TryFind call, assistant with
                | Some issuer, Some turn when issuer.id = turn.id -> tasks <- Map.add task issuer tasks
                | _ -> ()
            | _ -> ()

        calls, tasks

    let empty =
        { messages = Map.empty
          tasks = Map.empty
          liveTasks = Set.empty
          step = ModelStep.Inactive
          timeline = lazy ([], Set.empty, [])
          issuingTurns = lazy (Map.empty, Map.empty)
          position = 0L }

    let chain (records: SessionRecords) =
        let _, _, chain = records.timeline.Value
        chain

    let abandoned (records: SessionRecords) =
        let _, abandoned, _ = records.timeline.Value
        abandoned

    let addMessages (messages: MessageSnapshot list) (records: SessionRecords) =
        if messages.IsEmpty then
            records
        else
            let updated =
                (records.messages, messages)
                ||> List.fold (fun known message ->
                    match known.TryFind message.id with
                    | Some previous when not previous.queued && message.queued -> known
                    | _ -> known.Add(message.id, message))

            let view = lazy (timeline updated)

            { records with
                messages = updated
                timeline = view
                issuingTurns = lazy (let _, _, chain = view.Value in issuingTurns chain)
                position =
                    (records.position, messages)
                    ||> List.fold (fun latest message -> max latest message.sequence) }

    /// A task's states only advance; a history page read before a live update cannot move it back.
    let private progress =
        function
        | TaskRunState.Pending -> 0
        | TaskRunState.Waiting -> 1
        | TaskRunState.Running -> 2
        | TaskRunState.Done _ -> 3

    let addTasks (tasks: TaskSnapshot list) (records: SessionRecords) =
        let known, live =
            ((records.tasks, records.liveTasks), tasks)
            ||> List.fold (fun (known, live) task ->
                match known.TryFind task.id with
                | Some current when progress current.state > progress task.state -> known, live
                | _ ->
                    let live =
                        if task.state.settled then
                            live.Remove task.id
                        else
                            live.Add task.id

                    known.Add(task.id, task), live)

        { records with
            tasks = known
            liveTasks = live }

    let items (records: SessionRecords) =
        RecordProjection.items (chain records) (records.tasks |> Map.values |> List.ofSeq)

    let call (records: SessionRecords) (task: TaskSnapshot) =
        let byCall, byTask = records.issuingTurns.Value

        let issuing =
            byTask.TryFind task.id
            |> Option.orElseWith (fun () -> byCall.TryFind task.call_id)

        RecordProjection.taskCall issuing task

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

type SessionBrowserState =
    { page: (string * SessionPage) option
      expandedSessions: Set<string>
      focusedSessionId: string option
      attentionOnly: bool
      deletion: SessionDeletion option }

    static member Empty =
        { page = None
          expandedSessions = Set.empty
          focusedSessionId = None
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
type ModelPickerAction =
    | StepEffort of int
    | EditCustom of provider: string option
    | ApplyProvider of provider: string option * model: string

[<RequireQualifiedAccess>]
type RuleGroup =
    | Allow
    | Ask
    | Deny

[<RequireQualifiedAccess>]
type HookGroup =
    | PreToolUse
    | PostToolUse
    | Stop

[<RequireQualifiedAccess>]
type SettingsCollection =
    | Providers
    | Mcp
    | Hooks of HookGroup

[<RequireQualifiedAccess>]
type SettingsDetail =
    | Collection of SettingsCollection
    | Provider of original: string option
    | Mount of index: int option
    | Hook of group: HookGroup * index: int option
    | Model of classifier: bool
    | PermissionsMode
    | Rules of RuleGroup
    | Shell
    | SessionProfile of names: string list
    | Instructions
    | SessionTools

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
    | DeleteProfile
    | StartProfile of browse: bool
    | ConfirmSessionDelete of string
    | DeleteSession
    | CancelSessionDelete

[<RequireQualifiedAccess>]
type ProfileDetail =
    | New
    | Loading of name: string
    | Edit of name: string
    | ConfirmDelete of name: string

type ChannelReturn =
    { channelId: string
      bookmark: TranscriptBookmark }

type ChannelStream = { handle: string; text: string }

type ChannelView =
    { snapshot: ChannelSnapshot
      messages: Map<int64, ChannelMessage>
      streams: Map<string, ChannelStream>
      syncedThrough: int64
      historyRequest: string option
      sender: string option }

type ChannelBrowser =
    { ids: string list
      next: string option }

[<RequireQualifiedAccess>]
type ChannelMemberSource =
    | Human
    | Session
    | Profile

[<RequireQualifiedAccess>]
type ChannelDetail =
    | Create of ChannelKind * ChannelMemberSpec list
    | Manage of baseline: ChannelSnapshot
    | Add of channelId: string option * ChannelMemberSource * profiles: string list
    | ConfirmDelete of string

[<RequireQualifiedAccess>]
type ChannelAction =
    | ListMore of string
    | Open of string
    | Manage of string
    | Create of ChannelKind
    | Add
    | MemberSource of ChannelMemberSource
    | ChooseDirectory
    | RemoveDraftMember of index: int * expected: ChannelMemberSpec
    | Save
    | ConfirmDelete of string
    | RemoveMember of actorId: string * handle: string
    | ToggleMuted of actorId: string * handle: string
    | TriggerMember of actorId: string * handle: string

[<RequireQualifiedAccess>]
type PanelState =
    | Settings of SettingsSnapshot option * editing: (PanelField * string) option * refused: bool
    | ModelPicker of SettingsSnapshot option * effort: string option * customProvider: string option
    | SettingsDetail of SettingsDetail * SettingsSnapshot option
    | Profiles of string list
    | Channels of ChannelBrowser
    | ChannelDetail of ChannelDetail
    | ProfileDetail of ProfileDetail
    | PathPicker of PathPickerState
    | Reference of ReferenceSearch option
    | Search of HistoryPage option
    | PromptHistory
    | Rewind
    | Question of QuestionSnapshot option
    | Sessions of SessionBrowserState
    | Status
    | Tools
    | Call of string
    | Item of ItemInspectionState
    | Diagnostics of ItemInspectionState
    | Help
    | Notice
    | Rename
    | Close
    | Leave

    member this.kind =
        match this with
        | PanelState.Settings _ -> PanelKind.Settings
        | PanelState.SettingsDetail _ -> PanelKind.SettingsDetail
        | PanelState.Profiles _ -> PanelKind.Profiles
        | PanelState.Channels _ -> PanelKind.Channels
        | PanelState.ChannelDetail _ -> PanelKind.ChannelDetail
        | PanelState.ProfileDetail _ -> PanelKind.ProfileDetail
        | PanelState.ModelPicker _ -> PanelKind.ModelPicker
        | PanelState.PathPicker _ -> PanelKind.PathPicker
        | PanelState.Reference _ -> PanelKind.Reference
        | PanelState.Search _ -> PanelKind.Search
        | PanelState.PromptHistory -> PanelKind.PromptHistory
        | PanelState.Rewind -> PanelKind.Rewind
        | PanelState.Question _ -> PanelKind.Question
        | PanelState.Sessions _ -> PanelKind.Sessions
        | PanelState.Status -> PanelKind.Status
        | PanelState.Tools -> PanelKind.Tools
        | PanelState.Call _ -> PanelKind.Call
        | PanelState.Item _ -> PanelKind.Item
        | PanelState.Diagnostics _ -> PanelKind.Diagnostics
        | PanelState.Help -> PanelKind.Help
        | PanelState.Notice -> PanelKind.Notice
        | PanelState.Rename -> PanelKind.Rename
        | PanelState.Close -> PanelKind.Close
        | PanelState.Leave -> PanelKind.Leave

module PanelState =
    let create =
        function
        | PanelKind.Settings -> PanelState.Settings(None, None, false)
        | PanelKind.Profiles -> PanelState.Profiles []
        | PanelKind.Channels -> PanelState.Channels { ids = []; next = None }
        | PanelKind.ChannelDetail -> invalidArg "kind" "A channel detail requires a target."
        | PanelKind.SettingsDetail
        | PanelKind.ProfileDetail -> invalidArg "kind" "A detail page requires a target."
        | PanelKind.ModelPicker -> PanelState.ModelPicker(None, None, None)
        | PanelKind.PathPicker -> invalidArg "kind" "A path picker requires a setting target."
        | PanelKind.Reference -> PanelState.Reference None
        | PanelKind.Search -> PanelState.Search None
        | PanelKind.PromptHistory -> PanelState.PromptHistory
        | PanelKind.Rewind -> PanelState.Rewind
        | PanelKind.Question -> PanelState.Question None
        | PanelKind.Sessions -> PanelState.Sessions SessionBrowserState.Empty
        | PanelKind.Status -> PanelState.Status
        | PanelKind.Tools -> PanelState.Tools
        | PanelKind.Call -> PanelState.Call ""
        | PanelKind.Item -> PanelState.Item ItemInspectionState.empty
        | PanelKind.Diagnostics -> PanelState.Diagnostics ItemInspectionState.empty
        | PanelKind.Help -> PanelState.Help
        | PanelKind.Notice -> PanelState.Notice
        | PanelKind.Rename -> PanelState.Rename
        | PanelKind.Close -> PanelState.Close
        | PanelKind.Leave -> PanelState.Leave

/// Navigation metadata is shared; each panel variant owns its accepted data.
type ClientPanel =
    { scope: obj
      listSelections: Map<PanelListKey, string>
      view: UiViewState
      editors: Map<PanelField, TextEditor>
      owner: string
      state: PanelState
      request: string option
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
        | PanelState.Settings(settings, _, _)
        | PanelState.ModelPicker(settings, _, _)
        | PanelState.SettingsDetail(_, settings) -> settings
        | _ -> None

    member this.settingField =
        match this.state with
        | PanelState.Settings(_, editing, _) -> Option.map fst editing
        | PanelState.ModelPicker _ when this.editors.ContainsKey PanelField.CustomModel -> Some PanelField.CustomModel
        | _ -> None

    member this.sessions =
        match this.state with
        | PanelState.Sessions browser -> Some browser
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
    let create owner state =
        { scope = obj ()
          listSelections = Map.empty
          view = UiViewState.Empty
          editors = Map.empty
          owner = owner
          state = state
          request = None
          notice = None }

    let updateSessions update panel =
        match panel.state with
        | PanelState.Sessions browser ->
            { panel with
                state = PanelState.Sessions(update browser) }
        | _ -> panel

    let acceptSettings settings panel =
        match panel.state with
        | PanelState.Settings(_, editing, refused) ->
            { panel with
                state = PanelState.Settings(Some settings, editing, refused) }
        | PanelState.SettingsDetail(SettingsDetail.Collection _ as detail, _) ->
            { panel with
                state = PanelState.SettingsDetail(detail, Some settings) }
        | PanelState.ModelPicker(_, effort, customProvider) ->
            { panel with
                state = PanelState.ModelPicker(Some settings, effort, customProvider) }
        | _ -> panel

    let clearSettingEdit panel =
        match panel.state with
        | PanelState.Settings(settings, Some(field, _), _) ->
            { panel with
                state = PanelState.Settings(settings, None, false)
                editors = panel.editors.Remove field }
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

            { browser with
                page = Some(defaultArg query.query "", { page with entries = entries }) })

/// Each edit carries the value type accepted by its configuration field.
/// None removes the saved field and restores its configured default.
[<RequireQualifiedAccess>]
type internal SettingEdit =
    | Provider of string option
    | Model of string option
    | BaseUrl of string option
    | KeyEnvironment of string option
    | AuthFile of string option
    | ContextWindow of int64 option
    | MaxTokens of int64 option
    | ReasoningEffort of string option

module internal SettingFields =
    let private presets =
        [ "anthropic", "claude-sonnet-4-6", Some "ANTHROPIC_API_KEY"
          "openai", "gpt-5.4", Some "OPENAI_API_KEY"
          "openai-compat", "gpt-4o-mini", Some "OPENAI_API_KEY"
          "chatgpt", "gpt-5.4", None ]

    let private preset name =
        presets
        |> List.tryPick (fun (key, model, env) ->
            if name = key then
                Some(
                    { kind = key
                      base_url = None
                      key_env = env
                      auth_file = None },
                    model
                )
            else
                None)

    let providerChoices settings =
        settings
        |> Option.bind (fun (snapshot: SettingsSnapshot) -> snapshot.config.providers)
        |> Option.map (Map.keys >> Seq.toList)
        |> Option.defaultValue []

    let providerModels (settings: SettingsSnapshot option) name =
        settings
        |> Option.bind (fun snapshot -> snapshot.provider_models.TryFind name)
        |> Option.defaultValue []

    let suggestedModel (settings: SettingsSnapshot option) name =
        providerModels settings name
        |> List.tryHead
        |> Option.orElseWith (fun () ->
            settings
            |> Option.bind (fun snapshot -> snapshot.config.providers)
            |> Option.bind (Map.tryFind name)
            |> Option.bind (fun definition -> preset definition.kind)
            |> Option.map snd)

    let patch (settings: SettingsSnapshot) (edits: SettingEdit list) =
        let initial = settings.config
        let initialProviders = defaultArg initial.providers Map.empty

        let apply edit (state: ModelDto option * Map<string, ProviderDto>) =
            let model, providers = state

            match edit with
            | SettingEdit.Provider None -> Ok(None, providers)
            | SettingEdit.Provider(Some name) ->
                match model with
                | Some selected when selected.provider = name -> Ok state
                | _ ->
                    let select definition suggested =
                        let nameOfModel =
                            suggestedModel (Some settings) name
                            |> Option.orElse suggested
                            |> Option.orElseWith (fun () -> model |> Option.map _.model)

                        match nameOfModel with
                        | None -> Error "Choose a model for this provider in config.json."
                        | Some model ->
                            Ok(
                                Some
                                    { provider = name
                                      model = model
                                      reasoning_effort = None
                                      context_window = None
                                      max_tokens = None },
                                Map.add name definition providers
                            )

                    match Map.tryFind name providers, preset name with
                    | Some definition, _ -> select definition None
                    | None, Some(definition, suggested) -> select definition (Some suggested)
                    | _ -> Error "Choose a configured provider."

            | _ ->
                match model with
                | None -> Error "Choose a provider first."
                | Some selected ->
                    let definition = providers[selected.provider]

                    let model, definition =
                        match edit with
                        | SettingEdit.Model(Some value) -> { selected with model = value }, definition
                        | SettingEdit.ContextWindow value -> { selected with context_window = value }, definition
                        | SettingEdit.MaxTokens value -> { selected with max_tokens = value }, definition
                        | SettingEdit.ReasoningEffort value ->
                            { selected with
                                reasoning_effort = value },
                            definition
                        | SettingEdit.BaseUrl value -> selected, { definition with base_url = value }
                        | SettingEdit.KeyEnvironment value -> selected, { definition with key_env = value }
                        | SettingEdit.AuthFile value -> selected, { definition with auth_file = value }
                        | _ -> selected, definition

                    match edit with
                    | SettingEdit.Model None -> Error "Enter a model ID."
                    | _ -> Ok(Some model, Map.add selected.provider definition providers)

        (Ok(initial.model, initialProviders), edits)
        ||> List.fold (fun state edit -> Result.bind (apply edit) state)
        |> Result.map (fun (model, providers) ->
            [ if model <> initial.model then
                  ConfigurationSection.Model model
              if providers <> initialProviders then
                  ConfigurationSection.Providers(Some providers) ])

    let field name (value: ProviderSettings option) =
        match value with
        | None -> ""
        | Some value ->
            match name with
            | SettingField.Provider -> value.provider
            | SettingField.Model -> value.model
            | SettingField.BaseUrl -> value.base_url
            | SettingField.KeyEnvironment -> defaultArg value.key_env ""
            | SettingField.AuthFile -> defaultArg value.auth_file ""
            | SettingField.ContextWindow -> string<int64> value.context_window
            | SettingField.MaxTokens -> string<int64> value.max_tokens
            | SettingField.ReasoningEffort -> defaultArg value.reasoning_effort ""
            | _ -> ""

    let savedField name settings =
        field name (settings |> Option.bind _.saved)

    let modelChoices settings =
        settings |> Option.map _.model_choices |> Option.defaultValue []

    let modelChoicesFor provider settings =
        match provider with
        | Some name -> providerModels settings name
        | None -> modelChoices settings

    let reasoningChoices settings =
        match
            settings
            |> Option.map _.reasoning_choices
            |> Option.defaultValue []
            |> List.filter ((<>) "")
        with
        | [] -> [ "low"; "medium"; "high" ]
        | choices -> choices

    let choices settings =
        function
        | PanelField.Default SettingField.Provider ->
            providerChoices settings @ (presets |> List.map (fun (name, _, _) -> name))
            |> List.distinct
        | PanelField.Session SettingField.Provider -> providerChoices settings
        | PanelField.Default SettingField.Model
        | PanelField.Session SettingField.Model -> modelChoices settings
        | PanelField.Default SettingField.ReasoningEffort
        | PanelField.Session SettingField.ReasoningEffort -> "" :: reasoningChoices settings
        | _ -> []

    let defaultEdit (name: SettingField) (draft: string) =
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
        | SettingField.Provider -> Ok(SettingEdit.Provider value)
        | SettingField.Model -> Ok(SettingEdit.Model value)
        | SettingField.BaseUrl -> Ok(SettingEdit.BaseUrl value)
        | SettingField.KeyEnvironment -> Ok(SettingEdit.KeyEnvironment value)
        | SettingField.AuthFile -> Ok(SettingEdit.AuthFile value)
        | SettingField.ReasoningEffort -> Ok(SettingEdit.ReasoningEffort value)
        | SettingField.ContextWindow -> integer SettingEdit.ContextWindow
        | SettingField.MaxTokens -> integer SettingEdit.MaxTokens
        | _ -> Error "This setting only applies to the current chat."

module internal AvatarSettingFields =
    let defaultsForModel model : AvatarOptions =
        { Model = model
          Display = AvatarDisplay.Auto }

    let rawValue field (avatar: AvatarOptions option) =
        match avatar with
        | None -> ""
        | Some options ->
            match field with
            | AvatarSettingField.Model -> options.Model
            | AvatarSettingField.Display -> AvatarOptions.displayKey options.Display

    let displayValue field avatar =
        match avatar, field with
        | None, AvatarSettingField.Model -> "disabled"
        | None, _ -> "not set"
        | _ -> rawValue field avatar

    let choices field =
        match field with
        | AvatarSettingField.Model -> []
        | AvatarSettingField.Display -> [ "auto"; "chars"; "braille"; "kitty"; "sixel" ]

    let apply field (draft: string) (preferences: ClientPreferences) =
        let validate options =
            AvatarOptions.tryValidate options
            |> Result.map (fun valid -> { avatar = Some valid })

        match field, preferences.avatar with
        | AvatarSettingField.Model, _ when draft = "" -> Ok { avatar = None }
        | AvatarSettingField.Model, None -> validate (defaultsForModel draft)
        | AvatarSettingField.Model, Some options -> validate { options with Model = draft }
        | AvatarSettingField.Display, None -> Error "Choose a PMX file in the Avatar Model row first."
        | AvatarSettingField.Display, Some options ->
            AvatarOptions.parseDisplay draft
            |> Result.map (fun display -> { avatar = Some { options with Display = display } })

[<RequireQualifiedAccess>]
type PanelAction =
    | SetField of PanelField * TextEditor
    | SetFieldText of PanelField * string
    | EditSetting of PanelField * string
    | SetPart of int option
    | ClearSelectedField
    | SelectList of PanelListKey * string
    | SetFocusedSession of string option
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
        | PanelAction.SetFocusedSession id ->
            panel
            |> ClientPanel.updateSessions (fun browser -> { browser with focusedSessionId = id })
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
type SettingsSaveDestination =
    | Parent
    | Collection of selection: string option

[<RequireQualifiedAccess>]
type RequestContext =
    | Message of MessageOrigin
    | PrepareRewind of editorVersion: int64 * text: string
    | RestorePrompt of InputDraft
    | RecordText of displayId: string
    | ChannelAnswer of channelId: string
    | ChannelCancel
    | SettingsRead of panel: PanelKind
    | DetailSettingsSave of SettingsSaveDestination
    | InlineDefaultSave of scope: obj * field: PanelField * editorVersion: int64
    | Configuration
    | SessionMetadata
    | Default

type PendingRequest =
    {
        target: string
        panelScope: obj option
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
        | RequestContext.ChannelCancel -> ClientOperation.ChannelManagement
        | _ -> ClientOperation.ofRequest this.request

    member this.messageOrigin =
        match this.context with
        | RequestContext.Message origin -> origin
        | _ -> MessageOrigin.Composer

    member this.recordRead =
        match this.request, this.context with
        | Request.ReadHistory(_, { view = HistoryReadView.RecordText(record, field, range) }),
          RequestContext.RecordText entry ->
            Some
                { source = { record = record; entry = entry }
                  field = field
                  offset = range.offset }
        | _ -> None

type RecoveredDraft =
    { target: string
      editor: TextEditor
      admission: AdmissionState }

[<RequireQualifiedAccess>]
type PromptDraft =
    | Submitted of editor: TextEditor option * clearedVersion: int64 option
    | Recovered of RecoveredDraft

type CapabilityView =
    { query: string
      entries: CapabilityEntry list
      cursor: string option
      sessionId: string
      status: CapabilityStatus
      notice: string option }

/// Focus and reading state are client values, independent of rendered controls.
type Conversation =
    { session: string option
      workdir: string
      gitBranchCache: (string * string option * string option) option
      gitBranchRequest: (string * string * string option) option
      setup: SessionSetup
      providerChoice: BindingChoice
      modelChoice: BindingChoice
      effortChoice: BindingChoice
      items: Map<string, ClientItem>
      displayOrder: string list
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
      capabilities: CapabilityView option }

    member this.provider = this.providerChoice.value
    member this.model = this.modelChoice.value
    member this.effort = this.effortChoice.value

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

type ClientFocus =
    { key: string option
      region: FocusRegion }

    member this.composerControl = this.key |> Option.bind ComposerControl.tryOfKey

type SearchReturn =
    { target: string
      bookmark: TranscriptBookmark
      expanded: Set<string> }

[<RequireQualifiedAccess>]
type FocusReturn =
    | Surface of ClientFocus
    | Omni of ClientFocus
    | AvatarOverlay of ClientFocus
    | Search of SearchReturn

module FocusReturns =
    let surface =
        List.tryPick (function
            | FocusReturn.Surface focus -> Some focus
            | _ -> None)

    let omni =
        List.tryPick (function
            | FocusReturn.Omni focus -> Some focus
            | _ -> None)

    let avatarOverlay =
        List.tryPick (function
            | FocusReturn.AvatarOverlay focus -> Some focus
            | _ -> None)

    let search =
        List.tryPick (function
            | FocusReturn.Search returning -> Some returning
            | _ -> None)

    let private replace matches create value trail =
        let rest = trail |> List.filter (matches >> not)

        match value with
        | Some next -> create next :: rest
        | None -> rest

    let setSurface value =
        replace
            (function
            | FocusReturn.Surface _ -> true
            | _ -> false)
            FocusReturn.Surface
            value

    let setOmni value =
        replace
            (function
            | FocusReturn.Omni _ -> true
            | _ -> false)
            FocusReturn.Omni
            value

    let setAvatarOverlay value =
        replace
            (function
            | FocusReturn.AvatarOverlay _ -> true
            | _ -> false)
            FocusReturn.AvatarOverlay
            value

    let setSearch value =
        replace
            (function
            | FocusReturn.Search _ -> true
            | _ -> false)
            FocusReturn.Search
            value

type ClipboardPending =
    { operation: string
      target: string
      selection: (ReaderKey * TranscriptState) option }

type PreferencesPending =
    { operation: string
      target: string
      preferences: ClientPreferences
      panelScope: obj option
      inlineEditorVersion: int64 option }

[<RequireQualifiedAccess>]
type SessionDestination =
    | Panel of PanelKind
    | Call of string

[<RequireQualifiedAccess>]
type ClientAction =
    | SearchSessions of cursor: string option
    | OpenBrowserSession of displayed: string option * initial: string option
    | SearchHistory of cursor: string option
    | AppendQuestionAnswer of question: string * text: string
    | SubmitQuestionAnswer of session: string * question: string
    | SubmitSessionTitle
    | OpenLink of string
    | OpenConversationLink of session: string * target: string
    | OpenModelSettings
    | OpenAvatarSettings of AvatarSettingField
    | ModelPicker of ModelPickerAction
    | Detail of DetailAction
    | Channel of ChannelAction
    | OpenChannelSession of string
    | ReturnToChannel
    | ChannelSender of string
    | ChannelQuestion of int
    | CancelChannelMember of string
    | BrowseTools
    | SubmitInlineSetting
    | BrowseSetting of PanelField
    | PathPicker of PathPickerAction
    | SearchCapabilities
    | ToggleTool of string
    | StepSetting of PanelField * int
    | PanelGesture of scope: obj * actions: ClientAction list
    | AnswerQuestion of session: string * question: string * text: string
    | NewSession of string
    | SelectSession of string
    | VisitSession of session: string * destination: SessionDestination
    | OpenPanel of PanelKind
    | SwitchPanel of PanelKind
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
    | ComposerDelete
    | ComposerVertical of delta: int * textColumns: int
    | CopyComposerSelection
    | PasteComposerText of string
    | SetExiting of bool
    | SetReader of key: ReaderKey * reader: TranscriptState
    | OpenOmniPalette
    | ToggleOmniPalette
    | SetOmniEditor of TextEditor
    | MoveOmni of int
    | AcceptOmni of ClientAction option
    | AcceptSlash of ClientAction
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
    | CompactContext
    /// Switches the selected Session to the next permission mode: default, accept edits, plan, auto.
    | CyclePermissionMode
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
    | EnableAvatar of AvatarOptions
    | DisableAvatar of string
    | Avatar of AvatarAction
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

type TerminalInteractionState =
    { backtrackPrimed: bool
      clipboardPending: ClipboardPending option
      terminal: UiInteractionState
      editors: Map<EditorKey, TextEditor>
      exiting: bool
      avatar: AvatarInteraction option
      omniPalette: OmniPaletteState option
      slashIndex: int
      slashDismissed: string option
      readers: Map<ReaderKey, TranscriptState>
      historyPositions: Map<EditorKey, string array * int>
      focusReturns: FocusReturn list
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
          terminal = UiInteractionState.Empty
          editors = Map.empty
          exiting = false
          avatar = None
          omniPalette = None
          slashIndex = 0
          slashDismissed = None
          readers = Map.empty
          historyPositions = Map.empty
          focusReturns = []
          referenceOrigin = None }

type ClientSnapshot =
    {
        active: ActiveSurface
        lastSession: string
        channelReturn: ChannelReturn option
        channels: Map<string, ChannelView>
        subscribedChannel: string option
        channelOpenVersion: int64
        channelQuestion: string option
        requestPrefix: string
        requestSequence: int64
        workdir: string
        conversations: Map<string, Conversation>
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
    | ChannelSubscriptionFailed of channelId: string * ProtocolProblem
    | Disconnected of string
    | Reconnected
    /// Local paths found for a reference query, relative to the conversation's working directory.
    | PathsFound of id: string * paths: string list
    | PathPickerRead of id: string * Result<PathPickerReadResult, string>
    | ClipboardBusy of target: string
    | ClipboardStarted of operation: string * target: string * selection: (ReaderKey * TranscriptState) option
    | ClipboardFinished of operation: string * target: string * result: Result<unit, string>
    | ShellOutput of target: string * id: string * text: string
    | ShellFinished of target: string * id: string * share: bool * result: ShellResult
    | GitBranchRead of target: string * id: string * directory: string * branch: string option
    | PreferencesLoaded of Result<ClientPreferences, string>
    | PreferencesSaved of operation: string * result: Result<unit, string>

[<RequireQualifiedAccess>]
type ClientEffect =
    /// Lists local paths under a directory whose relative path contains the query.
    | SearchPaths of id: string * target: string * directory: string * query: string * delayMs: int
    | ReadPathPicker of id: string * PathPickerRead
    | Send of Request
    | Copy of target: string * text: string
    | CopySelection of readerKey: ReaderKey * snapshot: TranscriptState
    | RunShell of target: string * id: string * directory: string * command: string * share: bool
    | InterruptShell of string
    | ReadGitBranch of target: string * id: string * directory: string
    | Reconnect
    | OpenLink of string
    | FocusNext
    | PanAvatar of columns: int * rows: int * dx: int * dy: int
    | SavePreferences of operation: string * preferences: ClientPreferences
    | ApplyAvatar of AvatarOptions option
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

        { setView
              { Lists = merge view.Lists panel.view.Lists
                Scrolls = merge view.Scrolls panel.view.Scrolls
                ManualScrolls = Set.union view.ManualScrolls panel.view.ManualScrolls
                Horizontal = merge view.Horizontal panel.view.Horizontal
                EditorColumns = merge view.EditorColumns panel.view.EditorColumns
                EditorSeen = merge view.EditorSeen panel.view.EditorSeen }
              state with
            panel = Some { panel with view = UiViewState.Empty } }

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

    let pop (state: ClientSnapshot) =
        let next, _ = deactivate state

        match state.coveredPanels with
        | (panel, _) :: rest -> activate panel { next with coveredPanels = rest }
        | [] -> next

    let showConversation state =
        let next, _ = deactivate state

        { next with
            coveredPanels = []
            interaction =
                { next.interaction with
                    focusReturns =
                        next.interaction.focusReturns
                        |> FocusReturns.setSurface None
                        |> FocusReturns.setSearch None } }

    let switch page (state: ClientSnapshot) =
        let next =
            if (FocusReturns.search state.interaction.focusReturns).IsSome then
                showConversation state
            else
                deactivate state |> fst

        activate (ClientPanel.create state.selected page) next

    let openPanel page state = switch page (cover state)

    let map transform (state: ClientSnapshot) =
        { state with
            panel = state.panel |> Option.map transform
            coveredPanels = state.coveredPanels |> List.map (fun (panel, focus) -> transform panel, focus) }

    let mapConfiguration transform state =
        map
            (fun panel ->
                match panel.state with
                | PanelState.Settings _
                | PanelState.ModelPicker _
                | PanelState.SettingsDetail _ -> transform panel
                | _ -> panel)
            state

    let exists predicate (state: ClientSnapshot) =
        Option.exists predicate state.panel
        || List.exists (fst >> predicate) state.coveredPanels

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

type ClientCommand =
    { name: string
      purpose: string
      action: ClientAction }

module ClientCommands =
    let root =
        [ { name = "clear"
            purpose = "Start a new chat"
            action = ClientAction.NewSession "" }
          { name = "resume"
            purpose = "Resume a previous chat"
            action = ClientAction.OpenPanel PanelKind.Sessions }
          { name = "model"
            purpose = "Switch model & effort"
            action = ClientAction.OpenModelSettings }
          { name = "config"
            purpose = "Edit settings"
            action = ClientAction.OpenPanel PanelKind.Settings }
          { name = "profiles"
            purpose = "Manage session profiles"
            action = ClientAction.OpenPanel PanelKind.Profiles }
          { name = "channels"
            purpose = "Manage group chats and DMs"
            action = ClientAction.OpenPanel PanelKind.Channels }
          { name = "tools"
            purpose = "Manage allowed tools"
            action = ClientAction.OpenPanel PanelKind.Tools }
          { name = "avatar"
            purpose = "Configure 3D character"
            action = ClientAction.OpenAvatarSettings AvatarSettingField.Model }
          { name = "status"
            purpose = "Show session & model info"
            action = ClientAction.OpenPanel PanelKind.Status }
          { name = "compact"
            purpose = "Summarize chat to free context"
            action = ClientAction.CompactContext }
          { name = "rewind"
            purpose = "Jump back to an earlier prompt"
            action = ClientAction.OpenPanel PanelKind.Rewind }
          { name = "cd"
            purpose = "Change working directory"
            action = ClientAction.BrowseSetting(PanelField.Session SettingField.Workdir) }
          { name = "copy"
            purpose = "Copy last reply"
            action = ClientAction.CopyLatest }
          { name = "search"
            purpose = "Find text in this chat"
            action = ClientAction.OpenPanel PanelKind.Search }
          { name = "exit"
            purpose = "Exit Galatea"
            action = ClientAction.Quit } ]

    let secondary =
        [ { name = "back"
            purpose = "Return to the channel"
            action = ClientAction.ReturnToChannel }
          { name = "rename"
            purpose = "Edit the session title"
            action = ClientAction.OpenPanel PanelKind.Rename }
          { name = "fork"
            purpose = "Branch into a new chat"
            action = ClientAction.ForkConversation }
          { name = "warnings"
            purpose = "Review alerts"
            action = ClientAction.OpenPanel PanelKind.Notice }
          { name = "stop"
            purpose = "Stop the current reply"
            action = ClientAction.StopAgent }
          { name = "close"
            purpose = "End this chat"
            action = ClientAction.OpenPanel PanelKind.Close }
          { name = "help"
            purpose = "Show keyboard shortcuts"
            action = ClientAction.OpenPanel PanelKind.Help }
          { name = "stop-host"
            purpose = "Stop work in all chats"
            action = ClientAction.QuitAgent }
          { name = "answer"
            purpose = "Answer a question or approval"
            action = ClientAction.OpenPanel PanelKind.Question }
          { name = "permission-mode"
            purpose = "Cycle the permission mode"
            action = ClientAction.CyclePermissionMode } ]

    let registry = root @ secondary
