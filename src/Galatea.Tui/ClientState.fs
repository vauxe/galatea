namespace Galatea.Tui

open System
open System.Text.Json
open System.Text.Json.Nodes
open Galatea.Protocol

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

type ClientItem =
    { id: string
      kind: string
      label: string
      text: string
      sequence: int64
      state: string
      call: string option
      turn: string option
      attempt: string option
      record: string option
      arguments: string option
      parts: JsonElement list
      availability: string option
      partCount: int64 option
      fullText: Map<string, string>
      contentSlices: Map<int, JsonElement>
      metadata: JsonElement option }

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

type Conversation =
    { session: string option
      workdir: string
      model: string option
      effort: string option
      items: Map<string, ClientItem>
      cursor: string option
      historyLoaded: bool
      loadingHistory: bool
      reveal: string option
      expanded: Set<string>
      shellMode: bool
      shareShell: bool
      shellRunning: string option
      shellPending: bool
      cancelPending: bool
      references: CapturedReference list
      reader: ClientReader option
      readerVisible: bool }

type ClientPanel =
    { name: string
      request: string option
      data: JsonElement option
      notice: string option }

type PendingRequest =
    { target: string
      operation: string
      request: Request }

type ClientState =
    { selected: string
      workdir: string
      conversations: Map<string, Conversation>
      sessions: Map<string, SessionSnapshot>
      calls: Map<string, CallSnapshot>
      pending: Map<string, PendingRequest>
      queued: Map<string, Message list>
      messageOrder: string list
      restored: Set<string>
      replyParts: Map<string, Map<string, int64 * string>>
      historyConfirmed: Set<string>
      shellInputs: Map<string, string>
      recordProgress: Map<string * string * string, int64 * string>
      pendingCopy: (string * string * string) option
      contentPartRequests: Map<string, string * int>
      configuration: JsonElement option
      workView: ClientWorkView
      settings: ClientPanel
      panel: ClientPanel option
      connected: bool
      notice: string option
      attention: Set<string> }

[<RequireQualifiedAccess>]
type ClientAction =
    | NewSession of string
    | SelectSession of string
    | OpenPanel of string
    | ClosePanel
    | RestorePanel of ClientPanel
    | OpenWorkspace
    | InspectReference of string
    | CloseReader
    | ShowConversation
    | OpenSettings
    | SendMessage of id: string * text: string
    | RetryPending of id: string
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
    | RunShell of id: string * command: string * terminal: bool
    | Interrupt
    | RemoveReference of string
    | CopyLatest
    | CopyItem of displayId: string * field: string
    | Copy of string
    | Notice of string
    | Quit

[<RequireQualifiedAccess>]
type ClientEvent =
    | Act of ClientAction
    | Received of Notification
    | Disconnected of string
    | Reconnected
    | ShellOutput of target: string * id: string * text: string
    | ShellFinished of target: string * id: string * share: bool * result: ShellResult

[<RequireQualifiedAccess>]
type ClientEffect =
    | Send of Request
    | RestoreDraft of target: string * text: string
    | ClearRenameDraft of target: string * title: string
    | Copy of string
    | RunShell of target: string * id: string * directory: string * command: string * share: bool * terminal: bool
    | InterruptShell of string
    | Quit

module ClientState =
    let private fresh workdir =
        { session = None
          workdir = workdir
          model = None
          effort = None
          items = Map.empty
          cursor = None
          historyLoaded = false
          loadingHistory = false
          reveal = None
          expanded = Set.empty
          shellMode = false
          shareShell = true
          shellRunning = None
          shellPending = false
          cancelPending = false
          references = []
          reader = None
          readerVisible = false }

    let create workdir selector =
        { selected = selector
          workdir = workdir
          conversations = Map.ofList [ selector, fresh workdir ]
          sessions = Map.empty
          calls = Map.empty
          pending = Map.empty
          queued = Map.empty
          messageOrder = []
          restored = Set.empty
          replyParts = Map.empty
          historyConfirmed = Set.empty
          shellInputs = Map.empty
          recordProgress = Map.empty
          pendingCopy = None
          contentPartRequests = Map.empty
          configuration = None
          workView = ClientWorkView.Conversation
          settings =
            { name = "settings"
              request = None
              data = None
              notice = None }
          panel = None
          connected = true
          notice = None
          attention = Set.empty }

    let private draft state workdir =
        let effective = state.configuration |> Option.bind (ClientJson.field "effective")

        let setting name =
            effective |> Option.map (ClientJson.text name) |> Option.filter ((<>) "")

        { fresh workdir with
            model = setting "model"
            effort = setting "reasoning_effort" }

    let conversation state = state.conversations[state.selected]

    let readerPanel state =
        (conversation state).reader
        |> Option.map (fun reader ->
            { name = reader.kind
              request = reader.request
              data = reader.data
              notice = reader.notice })

    let selectedSession state =
        (conversation state).session
        |> Option.bind state.sessions.TryFind
        |> Option.orElseWith (fun () ->
            state.sessions
            |> Map.toSeq
            |> Seq.map snd
            |> Seq.tryFind (fun s -> s.selector = state.selected))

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

    let private change target transform state =
        let current =
            state.conversations.TryFind target |> Option.defaultValue (fresh state.workdir)

        { state with
            conversations = state.conversations.Add(target, transform current) }

    let private nonempty text =
        if String.IsNullOrEmpty text then None else Some text

    let private requestId () = Guid.NewGuid().ToString("N")

    let private body kind id fields =
        ClientJson.objectValue ([ "kind", ClientJson.value kind; "id", ClientJson.value id ] @ fields)

    let query kind operation fields state =
        let id = requestId ()

        let target =
            if kind = "settings" || kind = "sessions" then
                []
            else
                targetFields state

        let payload =
            body kind id ([ "operation", ClientJson.value operation ] @ target @ fields)

        let request =
            match kind with
            | "workspace" -> Request.Workspace(id, payload)
            | "settings" -> Request.Settings(id, payload)
            | "sessions" -> Request.Sessions(id, body kind id fields)
            | _ -> Request.Recall(id, payload)

        ClientAction.SendRequest(operation, request)

    let queryConfiguration () =
        let id = requestId ()

        ClientAction.SendRequest(
            "configuration",
            Request.Settings(id, body "settings" id [ "operation", ClientJson.value "get" ])
        )

    let control name fields state =
        let id = requestId ()
        let target = (conversation state).session |> Option.defaultValue state.selected

        let payload =
            body
                "control"
                id
                ([ "session", ClientJson.value target; "control", ClientJson.value name ]
                 @ fields)

        ClientAction.SendRequest("control", Request.Control(id, payload))

    let private send target operation request state =
        if not state.connected then
            { state with
                notice = Some "Disconnected; reconnect before sending." },
            []
        else
            let id = Request.id request

            let order =
                match request with
                | Request.Message _ when not (List.contains id state.messageOrder) -> state.messageOrder @ [ id ]
                | _ -> state.messageOrder

            { state with
                messageOrder = order
                pending =
                    state.pending.Add(
                        id,
                        { target = target
                          operation = operation
                          request = request }
                    ) },
            [ ClientEffect.Send request ]

    let private rename title state =
        match (conversation state).session with
        | None ->
            { state with
                notice = Some "Send a message before naming this Session." },
            []
        | Some _ when String.IsNullOrWhiteSpace title ->
            { state with
                notice = Some "Enter a Session title." },
            []
        | Some _ when
            state.pending
            |> Map.exists (fun _ pending -> pending.target = state.selected && pending.operation = "rename")
            ->
            { state with
                notice = Some "A rename request is already pending." },
            []
        | Some session ->
            let id = requestId ()

            let payload =
                body "rename" id [ "session_id", ClientJson.value session; "title", ClientJson.value title ]

            send state.selected "rename" (Request.Rename(id, payload)) state

    let private loadRecordText target displayId record field offset state =
        let session = state.conversations[target].session

        let alreadyLoading =
            state.pending
            |> Map.exists (fun _ pending ->
                pending.target = target
                && pending.operation = "record_text"
                && (match pending.request with
                    | Request.Recall(_, body) ->
                        ClientJson.text "entry" body = displayId && ClientJson.text "field" body = field
                    | _ -> false))

        match session with
        | _ when alreadyLoading -> state, []
        | None -> state, []
        | Some session ->
            let id = requestId ()

            let request =
                Request.Recall(
                    id,
                    body
                        "recall"
                        id
                        [ "view", ClientJson.value "record_text"
                          "session_id", ClientJson.value session
                          "record", ClientJson.value record
                          "entry", ClientJson.value displayId
                          "field", ClientJson.value field
                          "offset", ClientJson.integer offset
                          "maximum_bytes", ClientJson.integer 16384L ]
                )

            send target "record_text" request state

    let private loadContentPart target displayId index digest offset state =
        match state.conversations[target].session with
        | None -> state, []
        | Some session ->
            let id = requestId ()

            let request =
                Request.Recall(
                    id,
                    body
                        "recall"
                        id
                        [ "view", ClientJson.value "content_bytes"
                          "session_id", ClientJson.value session
                          "digest", ClientJson.value digest
                          "offset", ClientJson.integer offset
                          "maximum_bytes", ClientJson.integer 16384L ]
                )

            let next, effects = send target "content_bytes" request state

            if effects.IsEmpty then
                next, effects
            else
                { next with
                    contentPartRequests = next.contentPartRequests.Add(id, (displayId, index)) },
                effects

    let private history target cursor around state =
        let view = state.conversations[target]

        match view.session with
        | None -> state, []
        | Some _ when not state.connected -> state, []
        | Some _ when view.loadingHistory -> state, []
        | Some session ->
            let id = requestId ()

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

            let next = change target (fun value -> { value with loadingHistory = true }) state
            send target "history" (Request.Recall(id, body "recall" id fields)) next

    let private item id kind label text sequence state =
        { id = id
          kind = kind
          label = label
          text = text
          sequence = sequence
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

    let private add target entry state =
        let entry =
            match state.shellInputs.TryFind entry.id with
            | Some displayId ->
                let local =
                    state.conversations.TryFind target
                    |> Option.bind (fun view -> view.items.TryFind displayId)

                match local with
                | Some existing ->
                    { existing with
                        sequence = entry.sequence
                        state = "complete"
                        label =
                            existing.label
                                .Replace(" · sharing", " · shared")
                                .Replace(" · share unconfirmed", " · shared") }
                | None ->
                    { entry with
                        id = displayId
                        kind = "shell"
                        label = "User shell · shared" }
            | None -> entry

        change
            target
            (fun view ->
                let previous = view.items.TryFind entry.id

                let items =
                    match previous with
                    | Some prior when
                        prior.sequence <> Int64.MaxValue
                        && (prior.sequence > entry.sequence
                            || prior.sequence = entry.sequence
                               && (prior.state = "complete" || not prior.fullText.IsEmpty))
                        ->
                        view.items
                    | _ -> view.items.Add(entry.id, entry)

                { view with items = items })
            state

    let private decodeItem (value: JsonElement) =
        { id = ClientJson.text "id" value
          kind = ClientJson.text "kind" value
          label = ClientJson.text "label" value
          text = ClientJson.text "text" value
          sequence = ClientJson.number "sequence" value
          state = ClientJson.text "state" value
          call = ClientJson.text "call" value |> nonempty
          turn = ClientJson.text "turn" value |> nonempty
          attempt = ClientJson.text "attempt" value |> nonempty
          record = ClientJson.text "record" value |> nonempty
          arguments = ClientJson.text "arguments" value |> nonempty
          parts = ClientJson.array "parts" value
          availability = ClientJson.text "availability" value |> nonempty
          partCount =
            ClientJson.field "part_count" value
            |> Option.map (fun _ -> ClientJson.number "part_count" value)
          fullText = Map.empty
          contentSlices = Map.empty
          metadata = ClientJson.field "metadata" value |> Option.map _.Clone() }

    let private beginMessage id text contextOnly capture state =
        let view = conversation state

        if String.IsNullOrWhiteSpace text && (contextOnly || view.references.IsEmpty) then
            state, []
        elif not state.connected then
            { state with
                notice = Some "Disconnected; the draft has not been sent." },
            []
        else
            let creating =
                state.pending
                |> Map.exists (fun _ pending ->
                    pending.target = state.selected
                    && match pending.request with
                       | Request.Message message -> message.session_id.IsNone
                       | _ -> false)

            let message =
                { id = id
                  session = if view.session.IsNone then Some state.selected else None
                  session_id = view.session
                  text = text
                  workdir = if view.session.IsNone then Some view.workdir else None
                  attachments = []
                  captures =
                    if contextOnly then
                        []
                    else
                        view.references |> List.map _.token
                  model = if view.session.IsNone then view.model else None
                  reasoning_effort = if view.session.IsNone then view.effort else None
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
                        state.selected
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
                | None -> add state.selected (item ("pending:" + id) "user" label text Int64.MaxValue "sending") state

            if creating then
                let waiting = next.queued.TryFind state.selected |> Option.defaultValue []

                { next with
                    queued = next.queued.Add(state.selected, waiting @ [ message ]) },
                []
            else
                send state.selected "message" (Request.Message message) next

    let rec update event state =
        match event with
        | ClientEvent.Act action ->
            match action with
            | ClientAction.NewSession id ->
                let id = if String.IsNullOrWhiteSpace id then requestId () else id

                { state with
                    selected = id
                    pendingCopy = None
                    conversations = state.conversations.Add(id, draft state state.workdir)
                    workView = ClientWorkView.Conversation
                    panel = None
                    notice = None },
                []
            | ClientAction.SelectSession id ->
                let key = keyFor id state

                let next =
                    if state.conversations.ContainsKey key then
                        state
                    else
                        let snapshot = state.sessions.TryFind id

                        let view =
                            { draft
                                  state
                                  (snapshot |> Option.map _.binding.workdir |> Option.defaultValue state.workdir) with
                                session = Some id }

                        { state with
                            conversations = state.conversations.Add(key, view) }

                let next =
                    { next with
                        selected = key
                        pendingCopy = None
                        workView = ClientWorkView.Conversation
                        panel = None
                        notice = None }

                history key None None next
            | ClientAction.OpenPanel name ->
                let next =
                    { state with
                        panel =
                            Some
                                { name = name
                                  request = None
                                  data = None
                                  notice = None } }

                let requested =
                    match name with
                    | "sessions" -> Some(query "sessions" "sessions" [ "include_ended", ClientJson.boolean true ] next)
                    | "model" -> Some(query "settings" "get" [] next)
                    | "files" -> Some(query "workspace" "list" [] next)
                    | "changes" -> Some(query "workspace" "git_status" [] next)
                    | _ -> None

                match requested with
                | Some action -> update (ClientEvent.Act action) next
                | None -> next, []
            | ClientAction.ClosePanel -> { state with panel = None }, []
            | ClientAction.RestorePanel saved -> { state with panel = Some saved }, []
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
                        notice = Some "Reference is no longer available." },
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
            | ClientAction.OpenSettings ->
                let next =
                    { state with
                        workView = ClientWorkView.Settings
                        panel = None
                        settings = { state.settings with notice = None } }

                update (ClientEvent.Act(query "settings" "get" [] next)) next
            | ClientAction.SendMessage(id, text) -> beginMessage id text false None state
            | ClientAction.RetryPending id ->
                match state.pending.TryFind id with
                | Some pending when state.connected ->
                    match pending.request with
                    | Request.Message _ -> state, [ ClientEffect.Send pending.request ]
                    | _ -> state, []
                | _ ->
                    { state with
                        notice = Some "No unconfirmed message is available to retry." },
                    []
            | ClientAction.SendRequest(operation, request) ->
                let next, effects = send state.selected operation request state

                if effects.IsEmpty then
                    next, effects
                else
                    match request, operation with
                    | Request.Workspace _, ("preview" | "git_diff") when
                        next.panel |> Option.exists (fun panel -> panel.name = "reference")
                        ->
                        { next with
                            panel =
                                next.panel
                                |> Option.map (fun panel ->
                                    { panel with
                                        request = Some(Request.id request)
                                        notice = None }) },
                        effects
                    | Request.Workspace(_, payload), ("preview" | "git_diff") ->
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
                                              request = Some(Request.id request)
                                              data = previous |> Option.bind _.data
                                              notice = None } })
                            next,
                        effects
                    | Request.Settings _, ("get" | "set_default" | "set_defaults") when
                        next.workView = ClientWorkView.Settings && next.panel.IsNone
                        ->
                        { next with
                            settings =
                                { next.settings with
                                    request = Some(Request.id request)
                                    notice = None } },
                        effects
                    | Request.Control _, "control" when next.workView = ClientWorkView.Settings && next.panel.IsNone ->
                        { next with
                            settings =
                                { next.settings with
                                    request = Some(Request.id request)
                                    notice = None } },
                        effects
                    | _ ->
                        { next with
                            panel =
                                if operation = "configuration" then
                                    next.panel
                                else
                                    next.panel
                                    |> Option.map (fun panel ->
                                        { panel with
                                            request = Some(Request.id request)
                                            notice = None }) },
                        effects
            | ClientAction.RenameSession title -> rename title state
            | ClientAction.LoadHistory(cursor, around) ->
                let next, effects = history state.selected cursor around state

                match around, effects with
                | Some id, _ :: _ -> change state.selected (fun v -> { v with reveal = Some id }) next, effects
                | _ -> next, effects
            | ClientAction.LoadRecordText(displayId, field) ->
                let view = conversation state

                match view.items.TryFind displayId with
                | None -> state, []
                | Some item when item.fullText.ContainsKey field -> state, []
                | Some item ->
                    let offset =
                        state.recordProgress.TryFind(state.selected, displayId, field)
                        |> Option.map fst
                        |> Option.defaultValue 0L

                    loadRecordText
                        state.selected
                        displayId
                        (item.record |> Option.defaultValue displayId)
                        field
                        offset
                        state
            | ClientAction.LoadContentPart(displayId, index) ->
                let view = conversation state

                let alreadyLoading =
                    state.contentPartRequests
                    |> Map.exists (fun _ part -> part = (displayId, index))

                match view.items.TryFind displayId with
                | _ when alreadyLoading -> state, []
                | Some item when index >= 0 && index < item.parts.Length ->
                    let part = item.parts[index]
                    let digest = ClientJson.text "digest" part

                    if digest = "" then
                        { state with
                            notice = Some "This part has no retained content digest." },
                        []
                    else
                        let offset =
                            item.contentSlices.TryFind index
                            |> Option.map (ClientJson.number "range_end")
                            |> Option.defaultValue 0L

                        match item.contentSlices.TryFind index with
                        | Some slice when ClientJson.flag "complete" slice -> state, []
                        | _ -> loadContentPart state.selected displayId index digest offset state
                | _ -> state, []
            | ClientAction.ClearReveal id ->
                change state.selected (fun v -> if v.reveal = Some id then { v with reveal = None } else v) state, []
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
                                "recall"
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
                    change
                        state.selected
                        (fun v ->
                            { v with
                                workdir = defaultArg workdir v.workdir
                                model = model |> Option.orElse v.model
                                effort = effort |> Option.orElse v.effort })
                        state,
                    []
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
                        update (ClientEvent.Act(control "bind" fields state)) state
            | ClientAction.ClearEffort ->
                if (conversation state).session.IsNone then
                    change state.selected (fun v -> { v with effort = None }) state, []
                else
                    update
                        (ClientEvent.Act(
                            control "bind" [ "reasoning_effort", JsonSerializer.SerializeToElement null ] state
                        ))
                        state
            | ClientAction.SetShellMode enabled ->
                change state.selected (fun v -> { v with shellMode = enabled }) state, []
            | ClientAction.SetShellSharing enabled ->
                change state.selected (fun v -> { v with shareShell = enabled }) state, []
            | ClientAction.RunShell(id, command, terminal) ->
                let view = conversation state

                if view.shellRunning.IsSome then
                    { state with
                        notice = Some "A user command is already running in this conversation." },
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
                            (item ("shell:" + id) "shell" ("User shell · " + command) "" Int64.MaxValue "running")

                    next,
                    [ ClientEffect.RunShell(state.selected, id, view.workdir, command, view.shareShell, terminal) ]
            | ClientAction.Interrupt ->
                let view = conversation state

                if view.shellMode then
                    match view.shellRunning with
                    | Some id when not view.shellPending ->
                        change state.selected (fun v -> { v with shellPending = true }) state,
                        [ ClientEffect.InterruptShell id ]
                    | _ -> state, []
                elif view.cancelPending then
                    state, []
                else
                    let next, effects = update (ClientEvent.Act(control "cancel" [] state)) state
                    change state.selected (fun v -> { v with cancelPending = true }) next, effects
            | ClientAction.RemoveReference token ->
                change
                    state.selected
                    (fun v ->
                        { v with
                            references = v.references |> List.filter (fun r -> r.token <> token) })
                    state,
                []
            | ClientAction.CopyLatest ->
                let latest =
                    (conversation state).items
                    |> Map.toSeq
                    |> Seq.map snd
                    |> Seq.filter (fun i -> i.kind = "assistant" && i.state = "complete")
                    |> Seq.sortByDescending _.sequence
                    |> Seq.tryHead

                match latest with
                | Some reply -> update (ClientEvent.Act(ClientAction.CopyItem(reply.id, "text"))) state
                | None ->
                    { state with
                        pendingCopy = None
                        notice = Some "No completed reply is available to copy." },
                    []
            | ClientAction.CopyItem(displayId, field) ->
                let item = (conversation state).items.TryFind displayId

                let content =
                    item
                    |> Option.bind (fun value ->
                        value.fullText.TryFind field
                        |> Option.orElseWith (fun () ->
                            if
                                value.availability = Some "chunked"
                                || value.availability = Some "unavailable"
                                || (field = "text"
                                    && (value.parts |> List.exists (fun part -> ClientJson.text "kind" part <> "text")))
                            then
                                None
                            elif field = "text" then
                                Some value.text
                            elif field = "arguments" then
                                value.arguments
                            else
                                None))

                match content, item with
                | Some text, _ -> { state with pendingCopy = None }, [ ClientEffect.Copy text ]
                | None, Some item when item.availability <> Some "unavailable" && state.connected ->
                    let loading =
                        { state with
                            pendingCopy = Some(state.selected, displayId, field)
                            notice = Some "Loading text to copy…" }

                    update (ClientEvent.Act(ClientAction.LoadRecordText(displayId, field))) loading
                | _ ->
                    { state with
                        pendingCopy = None
                        notice =
                            Some(
                                if state.connected then
                                    "Full text is unavailable."
                                else
                                    "Disconnected; reconnect before copying retained text."
                            ) },
                    []
            | ClientAction.Copy text -> { state with pendingCopy = None }, [ ClientEffect.Copy text ]
            | ClientAction.Notice text -> { state with notice = Some text }, []
            | ClientAction.Quit -> state, [ ClientEffect.Quit ]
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
                            | Request.Message message when
                                not message.context_only && not (state.restored.Contains id)
                                ->
                                Some(pending.target, message)
                            | _ -> None))

                let queuedMessages =
                    state.queued
                    |> Map.toList
                    |> List.collect (fun (target, messages) ->
                        messages
                        |> List.filter (fun message -> not message.context_only)
                        |> List.map (fun message -> target, message))

                let restore =
                    pendingMessages @ queuedMessages
                    |> List.groupBy fst
                    |> List.map (fun (target, messages) ->
                        ClientEffect.RestoreDraft(target, messages |> List.map (snd >> _.text) |> String.concat "\n"))

                let retained =
                    state.pending
                    |> Map.filter (fun _ request ->
                        match request.request with
                        | Request.Message _ -> true
                        | _ -> false)

                let restored =
                    pendingMessages
                    |> List.fold (fun (seen: Set<string>) (_, message) -> seen.Add message.id) state.restored

                let next =
                    { state with
                        connected = false
                        pendingCopy = None
                        contentPartRequests = Map.empty
                        pending = retained
                        queued = Map.empty
                        restored = restored
                        notice =
                            Some(
                                "Disconnected: "
                                + reason
                                + ". Pending admission is unknown; inspect or retry the same request explicitly."
                            ) }

                let views =
                    next.conversations
                    |> Map.map (fun _ view ->
                        { view with
                            loadingHistory = false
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
                                            label = "Interrupted" }
                                    else
                                        item) })

                { next with conversations = views }, restore
        | ClientEvent.Reconnected ->
            let next =
                { state with
                    connected = true
                    notice = Some "Reconnected; refreshing retained history." }

            history next.selected None None next
        | ClientEvent.ShellOutput(target, id, text) ->
            let view = state.conversations[target]

            match view.items.TryFind("shell:" + id) with
            | Some previous ->
                add
                    target
                    { previous with
                        text = previous.text + text }
                    state,
                []
            | None -> state, []
        | ClientEvent.ShellFinished(target, id, share, result) ->
            let text =
                result.output
                + (if result.truncated then
                       "\n[Output capture limit reached]"
                   else
                       "")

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

            let display =
                [ "Command: " + result.command
                  "Directory: " + result.directory
                  "Host: " + Environment.MachineName
                  "Capture: " + (if result.captured then "captured" else "not captured")
                  "Outcome: " + outcome
                  ""
                  "Output:"
                  if result.captured then
                      if text = "" then "[No output]" else text
                  else
                      "[Interactive terminal output was not captured]" ]
                |> String.concat "\n"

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
                    (item
                        ("shell:" + id)
                        "shell"
                        ("User shell · " + outcome + (if share then "" else " · local only"))
                        display
                        Int64.MaxValue
                        "complete")

            if not share then
                next, []
            else
                let metadata =
                    JsonSerializer.SerializeToElement
                        {| command = result.command
                           directory = result.directory
                           host = Environment.MachineName
                           exit_code = result.exitCode
                           interrupted = result.interrupted
                           captured = result.captured
                           truncated = result.truncated |}

                let sending = { next with selected = target }

                let sent, effects =
                    beginMessage
                        ("shell-" + id)
                        ("User shell: " + result.command + "\n" + outcome + "\n" + text)
                        true
                        (Some metadata)
                        sending

                { sent with selected = state.selected }, effects
        | ClientEvent.Received notification ->
            match notification with
            | Notification.Session snapshot ->
                let key =
                    if state.conversations.ContainsKey snapshot.selector then
                        snapshot.selector
                    else
                        keyFor snapshot.session state

                let next =
                    { state with
                        sessions = state.sessions.Add(snapshot.session, snapshot) }

                let next =
                    change
                        key
                        (fun v ->
                            { v with
                                session = Some snapshot.session
                                workdir = snapshot.binding.workdir
                                model = Some snapshot.binding.model
                                effort = snapshot.binding.reasoning_effort
                                cancelPending =
                                    if snapshot.running_calls = 0 then
                                        false
                                    else
                                        v.cancelPending })
                        next

                let attention =
                    if snapshot.blocked_calls.IsEmpty && snapshot.state <> "waiting" then
                        next.attention.Remove snapshot.session
                    else
                        next.attention.Add snapshot.session

                { next with attention = attention }, []
            | Notification.Accepted(id, session, input, sequence) ->
                match state.pending.TryFind id with
                | None -> state, []
                | Some pending ->
                    let wasRestored = state.restored.Contains id

                    let next =
                        { state with
                            pending = state.pending.Remove id
                            messageOrder = state.messageOrder |> List.filter ((<>) id)
                            restored = state.restored.Remove id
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
                            notice =
                                if wasRestored then
                                    Some
                                        "Admission confirmed. The restored draft remains in the composer; review it before sending again."
                                else
                                    state.notice }

                    match pending.request with
                    | Request.Message message ->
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
                                    { v with
                                        session = Some session
                                        references =
                                            if message.context_only then
                                                v.references
                                            else
                                                v.references
                                                |> List.filter (fun r -> not (List.contains r.token message.captures))
                                        items = v.items.Remove("pending:" + id) })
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
                                (item ("input:" + input) kind label message.text sequence "complete")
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
                            notice = Some "Accepted; waiting for the resulting state." },
                        []
            | Notification.Problem problem ->
                let pending = problem.id |> Option.bind state.pending.TryFind

                let copyFailed =
                    match pending, state.pendingCopy with
                    | Some pending, Some(target, entry, field) when pending.target = target ->
                        match pending.request with
                        | Request.Recall(_, body) ->
                            ClientJson.text "entry" body = entry && ClientJson.text "field" body = field
                        | _ -> false
                    | _ -> false

                let next =
                    { state with
                        pendingCopy = if copyFailed then None else state.pendingCopy
                        pending =
                            problem.id
                            |> Option.map state.pending.Remove
                            |> Option.defaultValue state.pending
                        contentPartRequests =
                            problem.id
                            |> Option.map state.contentPartRequests.Remove
                            |> Option.defaultValue state.contentPartRequests
                        messageOrder =
                            problem.id
                            |> Option.map (fun id -> state.messageOrder |> List.filter ((<>) id))
                            |> Option.defaultValue state.messageOrder
                        notice =
                            match pending with
                            | Some request when request.operation = "preview" || request.operation = "git_diff" ->
                                let currentReader =
                                    state.conversations.TryFind request.target |> Option.bind _.reader

                                if
                                    request.target = state.selected
                                    && (currentReader |> Option.exists (fun reader -> reader.request = problem.id))
                                then
                                    Some problem.text
                                else
                                    state.notice
                            | _ -> Some problem.text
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
                                { v with
                                    loadingHistory = false
                                    cancelPending = false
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

                        let next =
                            change
                                request.target
                                (fun v ->
                                    let items =
                                        waiting
                                        |> List.fold
                                            (fun (items: Map<string, ClientItem>) queued ->
                                                items.Remove("pending:" + queued.id))
                                            (v.items.Remove("pending:" + message.id))

                                    { v with items = items })
                                next

                        let next =
                            { next with
                                queued = next.queued.Remove request.target
                                restored = next.restored.Remove message.id }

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

                            let userDrafts =
                                waiting
                                |> List.filter (fun queued -> not queued.context_only)
                                |> List.map _.text

                            next,
                            (if userDrafts.IsEmpty then
                                 []
                             else
                                 [ ClientEffect.RestoreDraft(request.target, String.concat "\n" userDrafts) ])
                        elif state.restored.Contains message.id then
                            next, []
                        else
                            let restoredText =
                                message.text :: (waiting |> List.map _.text) |> String.concat "\n"

                            next, [ ClientEffect.RestoreDraft(request.target, restoredText) ]
                    | _ -> next, []
                | None -> next, []
            | Notification.Query(kind, id, data) ->
                match state.pending.TryFind id with
                | None -> state, []
                | Some pending ->
                    let next =
                        { state with
                            pending = state.pending.Remove id
                            contentPartRequests = state.contentPartRequests.Remove id }

                    if pending.operation = "rename" && kind = "renamed" then
                        let title =
                            match pending.request with
                            | Request.Rename(_, body) -> ClientJson.text "title" body
                            | _ -> ""

                        { next with
                            notice = Some "Session renamed." },
                        [ ClientEffect.ClearRenameDraft(pending.target, title) ]
                    elif pending.operation = "rename" then
                        { next with
                            notice = Some "Unexpected rename response." },
                        []
                    elif pending.operation = "content_bytes" then
                        match state.contentPartRequests.TryFind id, pending.request with
                        | Some(displayId, index), Request.Recall(_, requestBody) ->
                            let digest = ClientJson.text "digest" requestBody
                            let offset = ClientJson.number "offset" requestBody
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

                            if
                                ClientJson.text "digest" data <> digest
                                || start <> offset
                                || finish < start
                                || finish > total
                                || ClientJson.flag "complete" data <> (finish = total)
                                || (not (ClientJson.flag "complete" data) && finish = start)
                                || not validBytes
                            then
                                { next with
                                    notice = Some "Content bytes did not match the requested range." },
                                []
                            else
                                change
                                    pending.target
                                    (fun view ->
                                        { view with
                                            items =
                                                view.items
                                                |> Map.change
                                                    displayId
                                                    (Option.map (fun item ->
                                                        { item with
                                                            contentSlices =
                                                                item.contentSlices.Add(index, data.Clone()) })) })
                                    next,
                                []
                        | _ -> next, []
                    elif pending.operation = "record_text" then
                        let requestBody =
                            match pending.request with
                            | Request.Recall(_, body) -> body
                            | _ -> ClientJson.empty

                        let displayId = ClientJson.text "entry" requestBody
                        let record = ClientJson.text "record" requestBody
                        let field = ClientJson.text "field" requestBody
                        let key = pending.target, displayId, field

                        let offset, previous =
                            next.recordProgress.TryFind key |> Option.defaultValue (0L, "")

                        let start = ClientJson.number "range_start" data
                        let finish = ClientJson.number "range_end" data
                        let complete = ClientJson.flag "complete" data
                        let total = ClientJson.number "total_bytes" data
                        let chunk = ClientJson.text "text" data
                        let copying = next.pendingCopy = Some key

                        if
                            ClientJson.text "entry" data <> displayId
                            || ClientJson.text "field" data <> field
                            || start <> offset
                            || finish < start
                            || finish > total
                            || complete <> (finish = total)
                            || int64 (System.Text.Encoding.UTF8.GetByteCount chunk) <> finish - start
                            || (not complete && finish = start)
                        then
                            { next with
                                pendingCopy = if copying then None else next.pendingCopy
                                notice = Some "Record text response did not match the requested range." },
                            []
                        else
                            let combined = previous + chunk

                            if complete then
                                let doneState =
                                    { next with
                                        pendingCopy = if copying then None else next.pendingCopy
                                        notice = if copying then None else next.notice
                                        recordProgress = next.recordProgress.Remove key }

                                change
                                    pending.target
                                    (fun view ->
                                        { view with
                                            items =
                                                view.items
                                                |> Map.change
                                                    displayId
                                                    (Option.map (fun item ->
                                                        { item with
                                                            text = if field = "text" then combined else item.text
                                                            arguments =
                                                                if field = "arguments" then
                                                                    Some combined
                                                                else
                                                                    item.arguments
                                                            availability =
                                                                if field = "text" then
                                                                    Some "exact"
                                                                else
                                                                    item.availability
                                                            fullText = item.fullText.Add(field, combined) })) })
                                    doneState,
                                (if copying && next.selected = pending.target then
                                     [ ClientEffect.Copy combined ]
                                 else
                                     [])
                            else
                                let continuing =
                                    { next with
                                        recordProgress = next.recordProgress.Add(key, (finish, combined)) }

                                loadRecordText pending.target displayId record field finish continuing
                    elif pending.operation = "configuration" then
                        let effective = ClientJson.field "effective" data

                        let model =
                            effective |> Option.map (ClientJson.text "model") |> Option.bind nonempty

                        let effort =
                            effective
                            |> Option.map (ClientJson.text "reasoning_effort")
                            |> Option.bind nonempty

                        let demo =
                            effective
                            |> Option.exists (fun value ->
                                ClientJson.text "kind" value = "stub" || ClientJson.text "model" value = "echo")

                        { next with
                            configuration = Some(data.Clone())
                            conversations =
                                next.conversations
                                |> Map.map (fun _ view ->
                                    if view.session.IsSome then
                                        view
                                    else
                                        { view with
                                            model = view.model |> Option.orElse model
                                            effort = view.effort |> Option.orElse effort })
                            notice =
                                if demo then
                                    Some "Demo echo · /settings for a real model."
                                else
                                    next.notice },
                        []
                    elif
                        (pending.operation = "get"
                         || pending.operation = "set_default"
                         || pending.operation = "set_defaults")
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
                            entries
                            |> List.fold (fun current entry -> add pending.target entry current) next

                        let confirmed =
                            entries
                            |> List.filter (fun entry -> entry.kind = "assistant" && entry.state = "complete")
                            |> List.fold (fun (ids: Set<string>) entry -> ids.Add entry.id) next.historyConfirmed

                        let next =
                            { next with
                                historyConfirmed = confirmed }

                        let freshCursor = ClientJson.text "cursor" data |> nonempty

                        let paging =
                            match pending.request with
                            | Request.Recall(_, body) -> ClientJson.field "cursor" body |> Option.isSome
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
                                    loadingHistory = false
                                    historyLoaded = true })
                            next,
                        []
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

                        if token = "" then
                            { next with
                                notice = Some "Reference capture failed: no capture token." },
                            []
                        else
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

                            change
                                pending.target
                                (fun v ->
                                    { v with
                                        references = v.references @ [ reference ] })
                                { next with
                                    notice =
                                        if pending.target = next.selected then
                                            Some("Added " + reference.label + " to message.")
                                        else
                                            next.notice },
                            []
                    elif pending.operation = "detail" then
                        let entries = ClientJson.array "entries" data |> List.map decodeItem
                        let groups = entries |> List.groupBy _.call

                        let detailed =
                            groups
                            |> List.fold
                                (fun current (callId, records) ->
                                    match callId with
                                    | None -> current
                                    | Some id ->
                                        let head = records |> List.tryFind (fun record -> record.id = "call:" + id)

                                        let attempts =
                                            records
                                            |> List.filter (fun record -> record.kind = "attempt")
                                            |> List.sortBy _.sequence

                                        let arguments =
                                            head
                                            |> Option.bind _.arguments
                                            |> Option.map (fun value -> "Arguments\n" + value)

                                        let outcomes =
                                            attempts
                                            |> List.mapi (fun index attempt ->
                                                let title = sprintf "Attempt %d · %s" (index + 1) attempt.state

                                                let body =
                                                    if attempt.text <> "" then
                                                        attempt.text
                                                    elif attempt.availability = Some "unavailable" then
                                                        "[Content unavailable]"
                                                    else
                                                        ""

                                                title + (if body = "" then "" else "\n" + body))

                                        let text =
                                            arguments
                                            |> Option.toList
                                            |> fun values -> String.concat "\n\n" (values @ outcomes)

                                        change
                                            pending.target
                                            (fun view ->
                                                let existing = view.items.TryFind("call:" + id)

                                                let source = head |> Option.orElse existing

                                                match source with
                                                | None -> view
                                                | Some entry ->
                                                    { view with
                                                        items =
                                                            view.items.Add("call:" + id, { entry with text = text }) })
                                            current)
                                next

                        detailed, []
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
                        let panel =
                            next.panel
                            |> Option.map (fun p ->
                                if p.request = Some id && pending.target = next.selected then
                                    { p with
                                        request = None
                                        data = Some data
                                        notice = None }
                                else
                                    p)

                        { next with panel = panel }, []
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
                        { item ("call:" + call.call) "tool" displayLabel preview call.sequence displayState with
                            call = Some call.call
                            attempt = call.attempt
                            arguments = call.arguments }

                    let next =
                        if call.target = "model" || call.target = "reply" then
                            next
                        else
                            add target entry next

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

                    let prior = view.items.TryFind id |> Option.map _.text |> Option.defaultValue ""

                    let entry =
                        { item
                              id
                              (if reasoning then "reasoning" else "assistant")
                              (if reasoning then "Reasoning" else "Agent")
                              (prior + text)
                              Int64.MaxValue
                              "streaming" with
                            turn = Some turn
                            attempt = Some attempt }

                    if state.replyParts.ContainsKey id || state.historyConfirmed.Contains id then
                        state, []
                    else
                        add target entry state, []
            | Notification.Reply(session, call, sequence, text, turn, attempt) ->
                let target = keyFor session state

                let id =
                    match turn, attempt with
                    | Some t, Some a -> "stream:" + t + ":" + a
                    | _ -> "call:" + call

                let parts = state.replyParts.TryFind id |> Option.defaultValue Map.empty

                if parts.ContainsKey call || state.historyConfirmed.Contains id then
                    state, []
                else
                    let parts = parts.Add(call, (sequence, text))

                    let combined =
                        parts
                        |> Map.toList
                        |> List.sortBy (fun (call, (sequence, _)) -> sequence, call)
                        |> List.map (snd >> snd)
                        |> String.concat ""

                    let latestSequence = parts |> Map.toSeq |> Seq.map (snd >> fst) |> Seq.max

                    let entry =
                        { item id "assistant" "Agent" combined latestSequence "complete" with
                            call = Some call
                            turn = turn
                            attempt = attempt
                            record = attempt |> Option.orElse (Some("call:" + call))
                            // Reply notifications carry previews; copying reads the retained source.
                            availability = Some "chunked" }

                    let next =
                        { state with
                            replyParts = state.replyParts.Add(id, parts) }

                    change
                        target
                        (fun view ->
                            { view with
                                items = view.items.Add(id, entry) })
                        next,
                    []
            | Notification.Goal(session, _, goal) ->
                { state with
                    sessions =
                        state.sessions
                        |> Map.change session (Option.map (fun s -> { s with goal = Some goal })) },
                []

type ClientCommand =
    { name: string
      purpose: string
      slash: string option
      action: ClientAction }

module ClientCommands =
    let registry =
        [ { name = "New session"
            purpose = "Open a new conversation"
            slash = Some "/new"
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
            slash = None
            action = ClientAction.OpenPanel "changes" }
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
          { name = "Run in terminal"
            purpose = "Give an interactive program the terminal"
            slash = None
            action = ClientAction.OpenPanel "terminal" }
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
            slash = None
            action = ClientAction.OpenPanel "goal" }
          { name = "Budget"
            purpose = "Set the Session token budget"
            slash = None
            action = ClientAction.OpenPanel "budget" }
          { name = "Compact context"
            purpose = "Summarize model context"
            slash = None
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
