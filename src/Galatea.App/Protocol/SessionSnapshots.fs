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

type BindingSnapshot =
    { model: string
      reasoning_effort: string option
      workdir: string
      tools: string list
      permission_mode: SessionPermissionMode }

type ContextSnapshot =
    { estimated_tokens: int64 option
      window_tokens: int64 }

type QuestionSnapshot =
    { id: string
      text: string
      options: string list }

/// Shapes of the Session snapshot objects. Field names are the JSON member names.
module SnapshotWire =
    /// `kind` appears only on a Session notification; the last three members appear only on a list entry.
    type Snapshot =
        { kind: string option
          instance: string
          session: string
          selector: string
          title: string option
          preview: string
          parent: string option
          root: string
          head: string option
          state: SessionRunState
          question: QuestionSnapshot option
          binding: BindingSnapshot
          budget_limit: int64 option
          tokens_charged: int64
          owner_host: string option
          context: ContextSnapshot
          activity: string option
          priority: int64 option
          last_activity: int64 option }

/// A model step or tool call as the client tracks it, derived from tasks and streamed steps.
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

/// One Session as the host reports it: its settings, derived state, spend, and the message at its head.
/// Budgets belong to the root Session; a child charges its root.
type SessionSnapshot =
    {
        instance: string
        session: string
        selector: string
        title: string option
        preview: string
        parent: string option
        root: string
        /// The newest message on the active path; a rewind moves it to an earlier message.
        head: string option
        state: SessionRunState
        question: QuestionSnapshot option
        binding: BindingSnapshot
        budget_limit: int64 option
        tokens_charged: int64
        /// Another live host that runs this Session; this host can only read it.
        owner_host: string option
        context: ContextSnapshot
    }

module SessionSnapshot =
    open ReplyChecks

    let private validText maximum (value: string) =
        not (String.IsNullOrWhiteSpace value)
        && Encoding.UTF8.GetByteCount value <= maximum

    let private question (path: string) (question: QuestionSnapshot) : Result<QuestionSnapshot, string> =
        check
            (validText 256 question.id
             && validText ClientLimits.maxQuestionUtf8Bytes question.text
             && question.options.Length <= 6
             && List.distinct question.options = question.options
             && question.options |> List.forall (validText 256))
            (path + " is invalid.")
        |> Result.map (fun () -> question)

    /// Builds a snapshot from its wire object. Error paths start at `path`.
    let internal fromWire (path: string) (wire: SnapshotWire.Snapshot) : Result<SessionSnapshot, string> =
        result {
            let! _ = nonnegative path "tokens_charged" wire.tokens_charged
            let! _ = nonBlank path "session" wire.session
            let! _ = nonBlank path "root" wire.root
            let! _ = nonBlank path "instance" wire.instance
            let! _ = wire.owner_host |> traverseOption (nonBlank path "owner_host")
            let! question = wire.question |> traverseOption (question (at path "question"))
            let! _ = nonBlank (at path "binding") "workdir" wire.binding.workdir
            let! _ = nonnegative (at path "context") "window_tokens" wire.context.window_tokens

            return
                { instance = wire.instance
                  session = wire.session
                  selector = wire.selector
                  title = wire.title
                  preview = wire.preview
                  parent = wire.parent
                  root = wire.root
                  head = wire.head
                  state = wire.state
                  question = question
                  binding = wire.binding
                  budget_limit = wire.budget_limit
                  tokens_charged = wire.tokens_charged
                  owner_host = wire.owner_host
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
