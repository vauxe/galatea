namespace Galatea.Protocol

open System
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Text.Json.Serialization
open Galatea.App.ResultWorkflow

[<RequireQualifiedAccess>]
type HostMode =
    | Standalone
    | Shared

type HostSnapshot = { instance: string; mode: HostMode }

type GoalSnapshot =
    { revision: int64
      state: GoalRunState
      objective: string
      reason: string
      evidence: RecordId list }

type BindingSnapshot =
    { model: string
      reasoning_effort: string option
      workdir: string
      tools: string list }

type ContextSnapshot =
    { estimated_tokens: int64 option
      window_tokens: int64 }

/// Review status belongs to the command; it does not describe process completion.
type ApprovalSnapshot =
    { reviewer: string
      status: string
      rationale: string }

/// Shapes of the Session snapshot objects. Field names are the JSON member names.
/// A `JsonElement` member is written even when it has no value, so it must be present and may be null.
/// Members that older messages omit are `JsonElement` members that also accept absence:
/// the Call `target_kind`, `arguments`, `result`, `problem`, and `approval`, and the snapshot `question`.
module SnapshotWire =
    /// The `kind` member appears only on a Call notification.
    type Call =
        { kind: string option
          session: string
          call: string
          target: string
          target_kind: JsonElement
          state: string
          sequence: int64
          arguments: JsonElement
          result: JsonElement
          problem: JsonElement
          approval: JsonElement }

    type Approval =
        { reviewer: string
          status: string
          rationale: string }

    type Goal =
        { revision: int64
          state: string
          objective: string
          reason: string
          evidence: string list }

    type Question =
        { id: string
          text: string
          options: string list }

    type Binding =
        { model: string
          reasoning_effort: JsonElement
          workdir: string
          tools: string list }

    type Context =
        { estimated_tokens: JsonElement
          window_tokens: int64 }

    /// `kind` appears only on a Session notification; the last three members appear only on a list entry.
    type Snapshot =
        { kind: string option
          instance: string
          revision: int64
          session: string
          selector: string
          title: JsonElement
          preview: string
          parent: JsonElement
          state: string
          goal: JsonElement
          question: JsonElement
          binding: Binding
          budget_owner: string
          budget_limit: JsonElement
          balance: JsonElement
          history_position: int64
          path_position: int64
          active_calls: Call list
          tokens_charged: int64
          blocked_calls: string list
          running_calls: int
          context: Context
          activity: string option
          priority: int64 option
          last_activity: int64 option }

[<JsonConverter(typeof<CallSnapshotConverter>)>]
type CallSnapshot =
    { session: string
      call: string
      target: CallTargetView
      state: CallRunState
      sequence: int64

      arguments: string option
      result: string option
      problem: string option
      approval: ApprovalSnapshot option }

and CallSnapshotConverter() =
    inherit JsonConverter<CallSnapshot>()

    override _.Read(reader: byref<Utf8JsonReader>, _, _options) =
        use document = JsonDocument.ParseValue(&reader)

        let decoded =
            ReplyChecks.wire<SnapshotWire.Call> "$" document.RootElement
            |> Result.bind (fun wire ->
                check wire.kind.IsNone "$.kind is not a known field"
                |> Result.bind (fun () -> CallSnapshotDecoder.decode "$" wire))

        match decoded with
        | Ok snapshot -> snapshot
        | Error message -> raise (JsonException message)

    override _.Write(writer, value, options) =
        let kind =
            match value.target with
            | CallTargetView.Model -> Some "model"
            | CallTargetView.Compaction -> Some "compaction"
            | CallTargetView.Tool _ -> Some "tool"
            | CallTargetView.Unclassified _ -> None

        JsonSerializer.Serialize(
            writer,
            {| session = value.session
               call = value.call
               target = value.target.name
               target_kind = kind
               state = value.state
               sequence = value.sequence
               arguments = value.arguments
               result = value.result
               problem = value.problem
               approval = value.approval |},
            options
        )

/// Maps a Call wire object to its snapshot. Error paths start at `path`.
and CallSnapshotDecoder private () =
    static member private target (path: string) (wire: SnapshotWire.Call) =
        result {
            match! ReplyChecks.tolerant<string> path "target_kind" wire.target_kind with
            | Some "model" when wire.target = "model" -> return CallTargetView.Model
            | Some "compaction" when wire.target = "compact" -> return CallTargetView.Compaction
            | Some "tool" -> return CallTargetView.Tool wire.target
            | None -> return CallTargetView.Unclassified wire.target
            | Some _ -> return! Error(ReplyChecks.at path "target_kind" + " is not a valid Call target category.")
        }

    static member private approval (path: string) (wire: SnapshotWire.Call) =
        result {
            match! ReplyChecks.tolerant<SnapshotWire.Approval> path "approval" wire.approval with
            | None -> return None
            | Some approval ->
                let at = ReplyChecks.at (ReplyChecks.at path "approval")

                do!
                    check
                        (List.contains approval.reviewer [ "model"; "user" ])
                        (at "reviewer" + " is not a known reviewer.")

                do!
                    check
                        (List.contains
                            approval.status
                            [ "reviewing"; "awaiting_user"; "approved"; "denied"; "failed"; "cancelled" ])
                        (at "status" + " is not a known review status.")

                return
                    Some
                        { reviewer = approval.reviewer
                          status = approval.status
                          rationale = approval.rationale }
        }

    static member decode (path: string) (wire: SnapshotWire.Call) : Result<CallSnapshot, string> =
        result {
            let! target = CallSnapshotDecoder.target path wire
            let! arguments = ReplyChecks.tolerant<string> path "arguments" wire.arguments
            let! output = ReplyChecks.tolerant<string> path "result" wire.result
            let! problem = ReplyChecks.tolerant<string> path "problem" wire.problem
            let! approval = CallSnapshotDecoder.approval path wire

            return
                { session = wire.session
                  call = wire.call
                  target = target
                  state = CallRunState.ofKey wire.state
                  sequence = wire.sequence
                  arguments = arguments
                  result = output
                  problem = problem
                  approval = approval }
        }

type QuestionSnapshot =
    { id: string
      text: string
      options: string list }

type SessionSnapshot =
    { instance: string
      revision: int64
      session: string
      selector: string
      title: string option
      preview: string
      parent: string option
      state: SessionRunState
      goal: GoalSnapshot option
      question: QuestionSnapshot option
      binding: BindingSnapshot
      budget_owner: string
      budget_limit: int64 option
      balance: int64 option
      history_position: int64
      path_position: int64
      active_calls: CallSnapshot list
      tokens_charged: int64
      blocked_calls: string list
      running_calls: int
      context: ContextSnapshot }

module SessionSnapshot =
    open ReplyChecks

    let private validText maximum (value: string) =
        not (String.IsNullOrWhiteSpace value)
        && Encoding.UTF8.GetByteCount value <= maximum

    let private evidenceItem (path: string) (value: string) =
        check (not (String.IsNullOrWhiteSpace value)) (path + " must not be empty.")
        |> Result.map (fun () -> RecordId.create value)

    let private goal (path: string) (wire: SnapshotWire.Goal) : Result<GoalSnapshot, string> =
        traverseAt path "evidence" evidenceItem wire.evidence
        |> Result.map (fun evidence ->
            { revision = wire.revision
              state = GoalRunState.ofKey wire.state
              objective = wire.objective
              reason = wire.reason
              evidence = evidence })

    let private question (path: string) (wire: SnapshotWire.Question) : Result<QuestionSnapshot, string> =
        check
            (validText 256 wire.id
             && validText Galatea.Runtime.HostExecutionAction.maximumQuestionBytes wire.text
             && wire.options.Length <= 6
             && List.distinct wire.options = wire.options
             && wire.options |> List.forall (validText 256))
            (path + " is invalid.")
        |> Result.map (fun () ->
            { id = wire.id
              text = wire.text
              options = wire.options })

    let private binding (path: string) (wire: SnapshotWire.Binding) : Result<BindingSnapshot, string> =
        result {
            let! effort = nullable<string> path "reasoning_effort" wire.reasoning_effort
            let! workdir = nonBlank path "workdir" wire.workdir

            return
                { model = wire.model
                  reasoning_effort = effort
                  workdir = workdir
                  tools = wire.tools }
        }

    let private context (path: string) (wire: SnapshotWire.Context) : Result<ContextSnapshot, string> =
        result {
            let! estimated = nullable<int64> path "estimated_tokens" wire.estimated_tokens
            let! window = nonnegative path "window_tokens" wire.window_tokens

            return
                { estimated_tokens = estimated
                  window_tokens = window }
        }

    let private activeCall (snapshot: string) (position: int64) (path: string) (wire: SnapshotWire.Call) =
        result {
            do! check wire.kind.IsNone (at path "kind" + " is not a known field")
            let! call = CallSnapshotDecoder.decode path wire
            do! check (not (String.IsNullOrWhiteSpace call.call)) (at path "call" + " must not be empty.")
            do! check (call.session = snapshot) (at path "session" + " must match the Session.")

            do!
                check
                    (call.sequence >= 0L && call.sequence <= position)
                    (at path "sequence" + " is outside the history position.")

            do!
                check
                    (List.contains call.state [ CallRunState.Admitted; CallRunState.Running; CallRunState.Blocked ])
                    (at path "state" + " is not an active Call state.")

            return call
        }

    let private counters (path: string) (wire: SnapshotWire.Snapshot) =
        result {
            let! _ = nonnegative path "history_position" wire.history_position
            let! _ = nonnegative path "path_position" wire.path_position
            let! _ = nonnegative path "revision" wire.revision
            let! _ = nonnegative path "tokens_charged" wire.tokens_charged
            let! _ = nonnegative path "running_calls" (int64 wire.running_calls)
            do! check (wire.path_position <= wire.history_position) "$.path_position cannot exceed $.history_position."
        }

    let private identity (path: string) (wire: SnapshotWire.Snapshot) =
        result {
            let! _ = nonBlank path "session" wire.session
            let! _ = nonBlank path "instance" wire.instance
            return ()
        }

    let private optionalValues (path: string) (wire: SnapshotWire.Snapshot) =
        result {
            let! title = nullable<string> path "title" wire.title
            let! parent = nullable<string> path "parent" wire.parent
            let! limit = nullable<int64> path "budget_limit" wire.budget_limit
            let! balance = nullable<int64> path "balance" wire.balance
            return title, parent, limit, balance
        }

    let private nested (path: string) (wire: SnapshotWire.Snapshot) =
        result {
            let! goal =
                nullable<SnapshotWire.Goal> path "goal" wire.goal
                |> Result.bind (traverseOption (goal (at path "goal")))

            let! question =
                tolerant<SnapshotWire.Question> path "question" wire.question
                |> Result.bind (traverseOption (question (at path "question")))

            let! binding = binding (at path "binding") wire.binding
            let! context = context (at path "context") wire.context

            let! calls =
                traverseAt path "active_calls" (activeCall wire.session wire.history_position) wire.active_calls

            do!
                check
                    ((calls |> List.map _.call |> Set.ofList).Count = calls.Length)
                    (at path "active_calls" + " repeats a Call.")

            return goal, question, binding, context, calls
        }

    /// Builds a snapshot from its wire object. Error paths start at `path`.
    let fromWire (path: string) (wire: SnapshotWire.Snapshot) : Result<SessionSnapshot, string> =
        result {
            do! counters path wire
            do! identity path wire
            let! title, parent, limit, balance = optionalValues path wire
            let! goal, question, binding, context, calls = nested path wire

            return
                { instance = wire.instance
                  revision = wire.revision
                  session = wire.session
                  selector = wire.selector
                  title = title
                  preview = wire.preview
                  parent = parent
                  state = SessionRunState.ofKey wire.state
                  goal = goal
                  question = question
                  binding = binding
                  budget_owner = wire.budget_owner
                  budget_limit = limit
                  balance = balance
                  history_position = wire.history_position
                  path_position = wire.path_position
                  active_calls = calls
                  tokens_charged = wire.tokens_charged
                  blocked_calls = wire.blocked_calls
                  running_calls = wire.running_calls
                  context = context }
        }

    let private forbid (path: string) (members: (string * bool) list) =
        match members |> List.tryFind snd with
        | Some(name, _) -> Error(at path name + " is not a known field")
        | None -> Ok()

    /// Decodes a Session notification, whose `kind` member the caller has already checked.
    let decodeNotification (root: JsonElement) =
        wire<SnapshotWire.Snapshot> "$" root
        |> Result.bind (fun wire ->
            forbid
                "$"
                [ "activity", wire.activity.IsSome
                  "priority", wire.priority.IsSome
                  "last_activity", wire.last_activity.IsSome ]
            |> Result.bind (fun () -> fromWire "$" wire))

    /// Decodes a plain snapshot. Snapshot queries and notifications share the same synchronization contract.
    let decode (root: JsonElement) =
        wire<SnapshotWire.Snapshot> "$" root
        |> Result.bind (fun wire ->
            forbid
                "$"
                [ "kind", wire.kind.IsSome
                  "activity", wire.activity.IsSome
                  "priority", wire.priority.IsSome
                  "last_activity", wire.last_activity.IsSome ]
            |> Result.bind (fun () -> fromWire "$" wire))

/// The accepted list ordering remains stable while later Session snapshots update its display.
type SessionListEntry =
    { snapshot: SessionSnapshot
      activity: string
      priority: int64
      last_activity: int64 }

type SessionPage =
    { entries: SessionListEntry list
      cursor: string option }

/// Shape of a Session page. Field names are the JSON member names.
module SessionPageWire =
    type Page =
        { entries: SnapshotWire.Snapshot list
          cursor: JsonElement }

module SessionPage =
    open ReplyChecks

    let encode (page: SessionPage) =
        let entries = JsonArray()

        for entry in page.entries do
            let item = (JsonSerializer.SerializeToNode entry.snapshot |> nonNull).AsObject()
            item["activity"] <- JsonValue.Create entry.activity
            item["priority"] <- JsonValue.Create entry.priority
            item["last_activity"] <- JsonValue.Create entry.last_activity
            entries.Add item

        let root = JsonObject()
        root["entries"] <- entries
        root["cursor"] <- JsonSerializer.SerializeToNode page.cursor
        root

    let private entry (path: string) (wire: SnapshotWire.Snapshot) : Result<SessionListEntry, string> =
        result {
            do! check wire.kind.IsNone (at path "kind" + " is not a known field")
            let! activity = wire.activity |> ofOption (at path "activity" + " is required")
            let! priority = wire.priority |> ofOption (at path "priority" + " is required")
            let! lastActivity = wire.last_activity |> ofOption (at path "last_activity" + " is required")
            let! snapshot = SessionSnapshot.fromWire path wire

            do! check (priority >= 0L && priority <= 2L) (at path "priority" + " must be between 0 and 2.")

            do! check (lastActivity >= 0L) (at path "last_activity" + " must be a nonnegative integer.")

            return
                { snapshot = snapshot
                  activity = activity
                  priority = priority
                  last_activity = lastActivity }
        }

    let rec private hasCycle (parents: Map<string, string option>) (visited: Set<string>) (id: string) =
        Set.contains id visited
        || match Map.tryFind id parents |> Option.flatten with
           | Some parent -> hasCycle parents (Set.add id visited) parent
           | None -> false

    let private hierarchy (entries: SessionListEntry list) =
        let ids = entries |> List.map _.snapshot.session |> Set.ofList

        let parents =
            entries
            |> List.map (fun entry -> entry.snapshot.session, entry.snapshot.parent)
            |> Map.ofList

        result {
            do! check (ids.Count = entries.Length) "$.entries repeats a Session."
            do! check (not (ids |> Set.exists (hasCycle parents Set.empty))) "$.entries contains a parent cycle."
        }

    /// Decodes a Session page. Error paths start at `$`.
    let decode (root: JsonElement) : Result<SessionPage, string> =
        result {
            let! wire = wire<SessionPageWire.Page> "$" root
            do! check (wire.entries.Length <= 100) "$.entries has more than 100 items."
            let! entries = traverseAt "$" "entries" entry wire.entries
            do! hierarchy entries
            let! cursor = nullable<string> "$" "cursor" wire.cursor
            return { entries = entries; cursor = cursor }
        }
