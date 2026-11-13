namespace Galatea.Protocol

open System
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Text.Json.Serialization
open Galatea.Core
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

type QuestionSnapshot =
    { id: string
      text: string
      options: string list }

/// Shapes of the Session snapshot objects. Field names are the JSON member names.
module SnapshotWire =
    /// The `kind` member appears only on a Call notification.
    type Call =
        { kind: string option
          session: string
          call: string
          target: string
          target_kind: string option
          state: string
          sequence: int64
          arguments: string option
          result: string option
          problem: string option
          summary: ToolSummary option
          approval: ApprovalSnapshot option }

    type Goal =
        { revision: int64
          state: string
          objective: string
          reason: string
          evidence: string list }

    /// `kind` appears only on a Session notification; the last three members appear only on a list entry.
    type Snapshot =
        { kind: string option
          instance: string
          revision: int64
          session: string
          selector: string
          title: string option
          preview: string
          parent: string option
          state: string
          goal: Goal option
          question: QuestionSnapshot option
          binding: BindingSnapshot
          budget_owner: string
          budget_limit: int64 option
          balance: int64 option
          history_position: int64
          path_position: int64
          active_calls: Call list
          tokens_charged: int64
          blocked_calls: string list
          running_calls: int
          context: ContextSnapshot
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
      summary: ToolSummary option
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

    override _.Write(writer, value, _options) =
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
               summary = value.summary
               approval = value.approval |},
            HostJson.options
        )

/// Maps a Call wire object to its snapshot. Error paths start at `path`.
and CallSnapshotDecoder private () =
    static member private target (path: string) (wire: SnapshotWire.Call) =
        result {
            match wire.target_kind with
            | Some "model" when wire.target = "model" -> return CallTargetView.Model
            | Some "compaction" when wire.target = "compact" -> return CallTargetView.Compaction
            | Some "tool" -> return CallTargetView.Tool wire.target
            | None -> return CallTargetView.Unclassified wire.target
            | Some _ -> return! Error(ReplyChecks.at path "target_kind" + " is not a valid Call target category.")
        }

    static member private approval (path: string) (wire: SnapshotWire.Call) =
        wire.approval
        |> traverseOption (ApprovalSnapshot.validate (ReplyChecks.at path "approval"))

    static member internal decode (path: string) (wire: SnapshotWire.Call) : Result<CallSnapshot, string> =
        result {
            let! target = CallSnapshotDecoder.target path wire
            let! approval = CallSnapshotDecoder.approval path wire

            return
                { session = wire.session
                  call = wire.call
                  target = target
                  state = CallRunState.ofKey wire.state
                  sequence = wire.sequence
                  arguments = wire.arguments
                  result = wire.result
                  problem = wire.problem
                  summary = wire.summary
                  approval = approval }
        }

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

    let private question (path: string) (question: QuestionSnapshot) : Result<QuestionSnapshot, string> =
        check
            (validText 256 question.id
             && validText Galatea.Runtime.HostExecutionAction.maximumQuestionBytes question.text
             && question.options.Length <= 6
             && List.distinct question.options = question.options
             && question.options |> List.forall (validText 256))
            (path + " is invalid.")
        |> Result.map (fun () -> question)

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

    /// Builds a snapshot from its wire object. Error paths start at `path`.
    let internal fromWire (path: string) (wire: SnapshotWire.Snapshot) : Result<SessionSnapshot, string> =
        result {
            let! _ = nonnegative path "history_position" wire.history_position
            let! _ = nonnegative path "path_position" wire.path_position
            let! _ = nonnegative path "revision" wire.revision
            let! _ = nonnegative path "tokens_charged" wire.tokens_charged
            let! _ = nonnegative path "running_calls" (int64 wire.running_calls)
            do! check (wire.path_position <= wire.history_position) "$.path_position cannot exceed $.history_position."
            let! _ = nonBlank path "session" wire.session
            let! _ = nonBlank path "instance" wire.instance
            let! goal = wire.goal |> traverseOption (goal (at path "goal"))
            let! question = wire.question |> traverseOption (question (at path "question"))
            let! _ = nonBlank (at path "binding") "workdir" wire.binding.workdir
            let! _ = nonnegative (at path "context") "window_tokens" wire.context.window_tokens

            let! calls =
                traverseAt path "active_calls" (activeCall wire.session wire.history_position) wire.active_calls

            do!
                check
                    ((calls |> List.map _.call |> Set.ofList).Count = calls.Length)
                    (at path "active_calls" + " repeats a Call.")

            return
                { instance = wire.instance
                  revision = wire.revision
                  session = wire.session
                  selector = wire.selector
                  title = wire.title
                  preview = wire.preview
                  parent = wire.parent
                  state = SessionRunState.ofKey wire.state
                  goal = goal
                  question = question
                  binding = wire.binding
                  budget_owner = wire.budget_owner
                  budget_limit = wire.budget_limit
                  balance = wire.balance
                  history_position = wire.history_position
                  path_position = wire.path_position
                  active_calls = calls
                  tokens_charged = wire.tokens_charged
                  blocked_calls = wire.blocked_calls
                  running_calls = wire.running_calls
                  context = wire.context }
        }

    let private decodeWith includeKind (root: JsonElement) =
        wire<SnapshotWire.Snapshot> "$" root
        |> Result.bind (fun wire ->
            let forbidden =
                [ if not includeKind then
                      "kind", wire.kind.IsSome
                  "activity", wire.activity.IsSome
                  "priority", wire.priority.IsSome
                  "last_activity", wire.last_activity.IsSome ]

            match forbidden |> List.tryFind snd with
            | Some(name, _) -> Error(at "$" name + " is not a known field")
            | None -> fromWire "$" wire)

    /// Decodes a Session notification, whose `kind` member the caller has already checked.
    let decodeNotification (root: JsonElement) = decodeWith true root

    /// Decodes a plain snapshot. Snapshot queries and notifications share the same synchronization contract.
    let decode (root: JsonElement) = decodeWith false root

/// The accepted list ordering remains stable while later Session snapshots update its display.
type SessionListEntry =
    { snapshot: SessionSnapshot
      activity: string
      priority: int64
      last_activity: int64 }

type SessionPage =
    { entries: SessionListEntry list
      cursor: string option }

module SessionPage =
    open ReplyChecks

    type Wire =
        { entries: SnapshotWire.Snapshot list
          cursor: string option }

    let encode (page: SessionPage) =
        let entries = JsonArray()

        for entry in page.entries do
            let item = (HostJson.serializeToNode entry.snapshot |> nonNull).AsObject()
            JsonOut.text item "activity" entry.activity
            JsonOut.int64 item "priority" entry.priority
            JsonOut.int64 item "last_activity" entry.last_activity
            entries.Add item

        let root = JsonObject()
        root["entries"] <- entries
        JsonOut.optText root "cursor" page.cursor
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

    /// Decodes a Session page. Error paths start at `$`.
    let decode (root: JsonElement) : Result<SessionPage, string> =
        result {
            let! wire = wire<Wire> "$" root
            do! check (wire.entries.Length <= 100) "$.entries has more than 100 items."
            let! entries = traverseAt "$" "entries" entry wire.entries
            let ids = entries |> List.map _.snapshot.session |> Set.ofList

            let parents =
                entries
                |> List.map (fun item -> item.snapshot.session, item.snapshot.parent)
                |> Map.ofList

            do! check (ids.Count = entries.Length) "$.entries repeats a Session."
            do! check (not (ids |> Set.exists (hasCycle parents Set.empty))) "$.entries contains a parent cycle."

            return
                { entries = entries
                  cursor = wire.cursor }
        }
