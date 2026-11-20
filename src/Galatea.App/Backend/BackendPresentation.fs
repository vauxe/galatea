namespace Galatea.App

open System
open System.Security.Cryptography
open System.Text
open Galatea.Protocol
open Galatea.Agent
open ResultWorkflow

/// Live presentation state of one backend. The service keeps it in a single cell and replaces it with
/// the results of the pure transitions below; durable facts stay in the store.
type internal Presentation =
    {
        revision: int64
        /// The streaming turn of each Session's current model request.
        turns: Map<SessionId, string>
        /// The last snapshot published for each Session, so unchanged snapshots are skipped.
        presented: Map<SessionId, SessionSnapshot>
        /// Selectors of root Sessions created through this host.
        selectors: Map<SessionId, string>
        captures: CaptureDrafts
    }

/// What the shell read about one Session after a change.
type internal Observed =
    {
        view: SessionView
        state: SessionState
        /// Another live host that runs the Session, when this host does not.
        owner: string option
    }

module internal Presentation =
    let empty =
        { revision = 0L
          turns = Map.empty
          presented = Map.empty
          selectors = Map.empty
          captures = CaptureDrafts.empty }

    let remember id selector presentation =
        { presentation with
            selectors = presentation.selectors.Add(id, selector) }

    /// The Session an event concerns.
    let sessionOf =
        function
        | Event.Delta(id, _, _)
        | Event.Retry(id, _, _, _)
        | Event.SessionChanged id -> id
        | Event.MessageAppended message -> message.session
        | Event.TaskChanged task
        | Event.PermissionRequested task -> task.session

    /// Whether presenting an event needs current Session facts. A delta needs them only to open its turn.
    let observes event presentation =
        match event with
        | Event.Delta(id, _, _) -> not (presentation.turns.ContainsKey id)
        | Event.Retry _ -> false
        | Event.MessageAppended _
        | Event.TaskChanged _
        | Event.PermissionRequested _
        | Event.SessionChanged _ -> true

    /// A new revision of a Session snapshot.
    let stamp context (observed: Observed) presentation =
        let revision = presentation.revision + 1L
        let id = observed.view.session.id

        BackendProjection.snapshot
            context
            (presentation.selectors.TryFind id)
            revision
            observed.state
            observed.owner
            observed.view,
        { presentation with
            revision = revision }

    /// A snapshot notification when the Session changed since the last one published.
    let session context (observed: Observed) presentation =
        let snapshot, presentation = stamp context observed presentation
        let id = observed.view.session.id

        match presentation.presented.TryFind id with
        | Some prior when { prior with revision = 0L } = { snapshot with revision = 0L } -> [], presentation
        | _ ->
            [ Notification.Session snapshot ],
            { presentation with
                presented = presentation.presented.Add(id, snapshot) }

    /// A model request's Call sorts after every record the client has read, so the client applies it
    /// rather than treating it as already reflected in history, including after a rewind.
    let private modelPosition (observed: Observed option) =
        1L + (observed |> Option.map _.view.historyPosition |> Option.defaultValue 0L)

    let private settle id (problem: string option) (observed: Observed option) presentation =
        match presentation.turns.TryFind id with
        | None -> [], presentation
        | Some turn ->
            let position = modelPosition observed

            [ Notification.Call(BackendProjection.modelCall id turn position CallRunState.Settled problem) ],
            { presentation with
                turns = presentation.turns.Remove id }

    /// The committed reply of an assistant turn, under the turn identity its deltas used,
    /// so clients replace the streamed text with the saved text.
    let private reply (observed: Observed option) (message: Message) presentation =
        match message.body with
        | MessageBody.Assistant turn when Loop.textOf turn.parts <> "" ->
            let turnId =
                presentation.turns.TryFind message.session
                |> Option.defaultWith (fun () -> BackendProjection.turnAfter message.session message.parent)

            let sequence =
                observed
                |> Option.bind (fun observed ->
                    observed.view.chain
                    |> List.tryFind (fun stored -> stored.message.id = message.id)
                    |> Option.map _.sequence)
                |> Option.defaultValue (modelPosition observed)

            [ Notification.Reply(
                  BackendProjection.sessionText message.session,
                  sprintf "%s:reply:%010d" turnId 0,
                  sequence,
                  Loop.textOf turn.parts,
                  Some turnId
              ) ]
        | _ -> []

    let private snapshotOf context (observed: Observed option) presentation =
        match observed with
        | Some observed -> session context observed presentation
        | None -> [], presentation

    /// The notifications for one core event, given the Session facts the shell observed after it.
    let event context (event: Event) (observed: Observed option) presentation =
        match event with
        | Event.Delta(id, reasoning, text) ->
            let opening, turn, presentation =
                match presentation.turns.TryFind id with
                | Some turn -> [], turn, presentation
                | None ->
                    let turn =
                        BackendProjection.turnAfter id (observed |> Option.bind _.view.session.head)

                    let position = modelPosition observed

                    [ Notification.Call(BackendProjection.modelCall id turn position CallRunState.Running None) ],
                    turn,
                    { presentation with
                        turns = presentation.turns.Add(id, turn) }

            opening
            @ [ Notification.Delta(BackendProjection.sessionText id, turn, reasoning, text) ],
            presentation
        | Event.MessageAppended message ->
            let replied = reply observed message presentation

            let settled, presentation =
                match message.body with
                | MessageBody.Assistant _
                | MessageBody.Summary _ -> settle message.session None observed presentation
                | MessageBody.Notice text -> settle message.session (Some text) observed presentation
                | MessageBody.Input _
                | MessageBody.Result _ -> [], presentation

            let control =
                match message.body, observed with
                | MessageBody.Notice text, Some observed ->
                    let sequence =
                        observed.view.chain
                        |> List.tryFind (fun stored -> stored.message.id = message.id)
                        |> Option.map _.sequence
                        |> Option.defaultValue observed.view.historyPosition

                    [ Notification.Control(
                          BackendProjection.sessionText message.session,
                          BackendProjection.messageText message.id,
                          sequence,
                          text
                      ) ]
                | _ -> []

            let snapshot, presentation = snapshotOf context observed presentation
            replied @ settled @ control @ snapshot, presentation
        | Event.TaskChanged task
        | Event.PermissionRequested task ->
            match observed with
            | Some observed ->
                let snapshot, presentation = session context observed presentation
                Notification.Call(BackendProjection.call context observed.view task) :: snapshot, presentation
            | None -> [], presentation
        | Event.Retry(id, attempt, delay, reason) ->
            [ Notification.Problem
                  { id = None
                    session = Some(BackendProjection.sessionText id)
                    code = ProblemCode.Unavailable
                    text =
                      "Model request attempt "
                      + string<int> attempt
                      + " failed; retrying in "
                      + string<int> (int (Math.Ceiling delay.TotalSeconds))
                      + " s: "
                      + reason } ],
            presentation
        | Event.SessionChanged id ->
            let settled, presentation = settle id (Some "Stopped.") observed presentation
            let snapshot, presentation = snapshotOf context observed presentation
            settled @ snapshot, presentation

/// How a selector names a root Session.
module internal Selectors =
    /// A deterministic plain file name for a root selector.
    let session (selector: string) =
        let hash = SHA256.HashData(Encoding.UTF8.GetBytes("root\n" + selector))
        SessionId("s" + Convert.ToHexStringLower(hash).Substring(0, 32))

/// A client control on the core.
[<RequireQualifiedAccess>]
type internal ControlAction =
    /// Interrupt the step and stop every task.
    | Stop
    | Close
    | Compact
    | Rewind of before: string
    | Fork of selector: string * before: string option
    | Budget of int64 option
    | Bind of BindingRequest

module internal Controls =
    /// The Session a control names and its action, or the problem a removed or invalid control answers.
    let decide (request: ControlRequest) =
        match request with
        | ControlRequest.Cancel session -> Ok(session, ControlAction.Stop)
        | ControlRequest.Close session -> Ok(session, ControlAction.Close)
        | ControlRequest.Compact session -> Ok(session, ControlAction.Compact)
        | ControlRequest.Rewind(session, before) -> Ok(session, ControlAction.Rewind before)
        | ControlRequest.Fork(session, selector, before) -> Ok(session, ControlAction.Fork(selector, before))
        | ControlRequest.Budget(_, tokens) when tokens < 0L -> Error "The budget must not be negative."
        | ControlRequest.Budget(session, tokens) ->
            Ok(session, ControlAction.Budget(if tokens = 0L then None else Some tokens))
        | ControlRequest.Bind(_, change) when change = BindingRequest.empty ->
            Error "bind requires an execution setting to change."
        | ControlRequest.Bind(session, change) -> Ok(session, ControlAction.Bind change)

    let private isUserInput (stored: StoredMessage) =
        match stored.message.body with
        | MessageBody.Input(Source.User, _) -> true
        | _ -> false

    /// The head a rewind before a user input moves to. A running Session must stop first.
    let rewindHead (view: SessionView) (state: SessionState) (before: string) =
        result {
            do! check (state <> SessionState.Running) "Stop the Session before rewinding it."

            let! input =
                view.chain
                |> List.tryFind (fun stored ->
                    BackendProjection.messageText stored.message.id = before && isUserInput stored)
                |> ofOption "The input is not on the active conversation path."

            return input.message.parent
        }

    /// The messages a fork keeps: the active chain before an input, or all of it.
    let forkMessages (view: SessionView) (before: string option) =
        let chain = view.chain |> List.map _.message

        match before with
        | None -> Ok chain
        | Some input ->
            chain
            |> List.tryFindIndex (fun message -> BackendProjection.messageText message.id = input)
            |> Option.map (fun index -> List.take index chain)
            |> ofOption "The input is not on the active conversation path."

    /// Settings after a binding change. `directory` is the resolved working directory of a changed workdir.
    let bind (toolNames: Set<string>) (settings: Settings) (change: BindingRequest) (directory: string option) =
        result {
            do!
                check
                    (change.model
                     |> Option.forall (fun model -> not (String.IsNullOrWhiteSpace model)))
                    "The model must not be blank."

            let! tools =
                match change.tools with
                | None -> Ok settings.tools
                | Some names ->
                    match names |> List.tryFind (fun name -> not (toolNames.Contains name)) with
                    | Some name -> Error("Unknown tool: " + name)
                    | None -> Ok(Set.ofList names)

            return
                { settings with
                    model = change.model |> Option.defaultValue settings.model
                    effort = change.reasoning_effort |> Option.defaultValue settings.effort
                    directory = directory |> Option.defaultValue settings.directory
                    tools = tools
                    mode =
                        change.permission_mode
                        |> Option.map PermissionModes.toCore
                        |> Option.defaultValue settings.mode }
        }

/// How a permission answer settles a prompt.
[<RequireQualifiedAccess>]
type internal Approval =
    | Deny
    | Once
    /// Approve and save these allow rules in the user configuration.
    | Always of rules: string list
    /// The answer to an `ask_user` question.
    | Reply of text: string

module internal Answers =
    /// Whether an answer text approves a permission prompt.
    let approves (reply: string) =
        let reply = reply.Trim()

        reply.StartsWith("Approve", StringComparison.OrdinalIgnoreCase)
        || String.Equals(reply, "yes", StringComparison.OrdinalIgnoreCase)

    /// The waiting task a question names and how the answer settles it.
    let decide (context: ProjectionContext) (view: SessionView) (question: string) (reply: string) =
        result {
            let! task =
                view.tasks
                |> List.tryFind (fun task ->
                    task.state = TaskState.Waiting
                    && (BackendProjection.call context view task).call = question)
                |> ofOption "This question is no longer awaiting an answer."

            if task.name = "ask_user" then
                do! check (not (String.IsNullOrWhiteSpace reply)) "The answer must not be empty."
                return task.id, Approval.Reply(reply.Trim())
            elif String.Equals(reply.Trim(), BackendProjection.alwaysAnswer, StringComparison.OrdinalIgnoreCase) then
                let! rules =
                    context.suggest view.session task.name task.arguments
                    |> ofOption "This call cannot be saved as a rule; approve it once instead."

                return task.id, Approval.Always rules
            elif approves reply then
                return task.id, Approval.Once
            else
                return task.id, Approval.Deny
        }

/// One Session in a listing, with the facts its filters read.
type internal SessionRow =
    { snapshot: SessionSnapshot
      activity: string
      priority: int64
      lastActivity: int64
      closed: bool }

module internal Listing =
    let row (snapshot: SessionSnapshot) (observed: Observed) =
        let activity, priority = BackendProjection.activity observed.state observed.view

        { snapshot = snapshot
          activity = activity
          priority = priority
          lastActivity = BackendProjection.lastActivity observed.view
          closed = observed.view.session.closed }

    let private matches (query: SessionsQuery) (row: SessionRow) =
        let snapshot = row.snapshot

        query.session_id |> Option.forall ((=) snapshot.session)
        && (query.include_ended || not row.closed)
        && (query.directory
            |> Option.forall (fun directory -> HostFilePath.samePath directory snapshot.binding.workdir))
        && (query.state |> Option.forall ((=) snapshot.state))
        && (not query.attention_only || row.priority = 0L)
        && (query.query
            |> Option.forall (fun wanted ->
                [ defaultArg snapshot.title ""
                  snapshot.preview
                  snapshot.session
                  snapshot.selector ]
                |> List.exists (fun value -> value.Contains(wanted, StringComparison.OrdinalIgnoreCase))))

    /// A page of matching Sessions: those needing attention first, then the most recently active.
    let page (query: SessionsQuery) (rows: SessionRow list) =
        result {
            let pageSize = defaultArg query.page_size 30

            let! offset =
                match query.cursor with
                | None -> Ok 0
                | Some cursor ->
                    match Int32.TryParse cursor with
                    | true, value when value >= 0 -> Ok value
                    | _ -> Error "Session cursor is invalid."

            let ordered =
                rows
                |> List.filter (matches query)
                |> List.sortBy (fun row -> row.priority, -row.lastActivity, row.snapshot.session)

            let page =
                ordered |> List.skip (min offset ordered.Length) |> List.truncate pageSize

            return
                { entries =
                    page
                    |> List.map (fun row ->
                        { snapshot = row.snapshot
                          activity = row.activity
                          priority = row.priority
                          last_activity = row.lastActivity })
                  cursor =
                    if offset + page.Length < ordered.Length then
                        Some(string<int> (offset + page.Length))
                    else
                        None }
        }

module internal Capabilities =
    /// The tools a Session can select, with its selection.
    let page (toolNames: Set<string>) (session: Session) (binding: BindingSnapshot) (query: CapabilityQuery) =
        result {
            do! check (query.query.Length <= 256) "Capability search is too long."

            do! check (query.page_size >= 1 && query.page_size <= 100) "Capability page size must be between 1 and 100."

            let entries =
                [ for name in toolNames do
                      let selected = session.settings.tools.Contains name

                      { id = "tool:" + name
                        kind = CapabilityKind.Tool
                        name = name
                        description = ""
                        source = Some "Galatea"
                        contract_key = Some name
                        selected = Some selected
                        available = Some true
                        activation = None
                        reason =
                          if selected then
                              None
                          else
                              Some "Not selected by this Session binding."
                        shortened = false } ]
                |> List.filter (fun entry -> entry.name.Contains(query.query, StringComparison.OrdinalIgnoreCase))

            let! offset =
                match query.cursor with
                | None -> Ok 0
                | Some cursor ->
                    match Int32.TryParse cursor with
                    | true, value when value >= 0 && value <= entries.Length -> Ok value
                    | _ -> Error "Capabilities changed or cursor does not match; refresh the list."

            let page = entries |> List.skip offset |> List.truncate query.page_size

            return
                { session_id = BackendProjection.sessionText session.id
                  version = String.concat "," (Set.toList toolNames)
                  binding = binding
                  entries = page
                  cursor =
                    if offset + page.Length < entries.Length then
                        Some(string<int> (offset + page.Length))
                    else
                        None }
        }

module internal Completion =
    /// Accepted work is incomplete while a Session of an accepted root waits for the user.
    let check (roots: Set<SessionId>) (sessions: (Session * SessionState) list) =
        let waiting =
            sessions
            |> List.exists (fun (session, state) ->
                roots.Contains session.root
                && match state with
                   | SessionState.WaitingForUser _ -> true
                   | _ -> false)

        ResultWorkflow.check
            (not waiting)
            "Accepted work is incomplete: a permission prompt is still waiting for an answer."
