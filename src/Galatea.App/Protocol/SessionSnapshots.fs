namespace Galatea.Protocol

open System
open System.Text.Json
open System.Text.Json.Nodes
open System.Text.Json.Serialization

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
        let root = document.RootElement
        let text = WireJson.text root
        let name = text "target"

        let target =
            match WireJson.optionalText root "target_kind" with
            | Some "model" when name = "model" -> CallTargetView.Model
            | Some "compaction" when name = "compact" -> CallTargetView.Compaction
            | Some "tool" -> CallTargetView.Tool name
            | None -> CallTargetView.Unclassified name
            | _ -> raise (JsonException "Invalid Call target category.")

        { session = text "session"
          call = text "call"
          target = target
          state = CallRunState.ofKey (text "state")
          sequence = root.GetProperty("sequence").GetInt64()
          arguments = WireJson.optionalText root "arguments"
          result = WireJson.optionalText root "result"
          problem = WireJson.optionalText root "problem"
          approval =
            match root.TryGetProperty "approval" with
            | true, value when value.ValueKind <> JsonValueKind.Null ->
                let reviewer = WireJson.text value "reviewer"
                let status = WireJson.text value "status"

                if
                    not (List.contains reviewer [ "model"; "user" ])
                    || not (
                        List.contains
                            status
                            [ "reviewing"; "awaiting_user"; "approved"; "denied"; "failed"; "cancelled" ]
                    )
                then
                    raise (JsonException "Invalid approval status.")

                Some
                    { reviewer = reviewer
                      status = status
                      rationale = WireJson.text value "rationale" }
            | _ -> None }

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
    /// Snapshot queries and notifications share the same synchronization contract.
    let decode (root: JsonElement) =
        try
            if root.ValueKind <> JsonValueKind.Object then
                invalidOp "Session snapshot must be an object."

            let names = root.EnumerateObject() |> Seq.map _.Name |> Seq.toList

            if (Set.ofList names).Count <> names.Length then
                invalidOp "Duplicate Session snapshot property."

            let mutable position = 0L
            let boundary = root.GetProperty "history_position"

            if
                boundary.ValueKind <> JsonValueKind.Number
                || not (boundary.TryGetInt64(&position))
                || position < 0L
            then
                invalidOp "Session history_position must be a nonnegative integer."

            if (root.GetProperty "active_calls").ValueKind <> JsonValueKind.Array then
                invalidOp "Session active_calls must be an array."

            for name in [ "selector"; "preview"; "state"; "budget_owner" ] do
                WireJson.text root name |> ignore

            for name in [ "revision"; "tokens_charged"; "running_calls"; "path_position" ] do
                match WireJson.optionalInt64 root name with
                | Some value when value >= 0L -> ()
                | _ -> invalidOp ("Session " + name + " must be a nonnegative integer.")

            let strings (value: JsonElement) name =
                let items = value.GetProperty(name: string)

                if
                    items.ValueKind <> JsonValueKind.Array
                    || (items.EnumerateArray()
                        |> Seq.exists (fun item -> item.ValueKind <> JsonValueKind.String))
                then
                    invalidOp ("Session " + name + " must be an array of text.")

            strings root "blocked_calls"
            let binding = root.GetProperty "binding"
            WireJson.text binding "model" |> ignore

            strings binding "tools"

            let context = root.GetProperty "context"

            match WireJson.optionalInt64 context "window_tokens" with
            | Some value when value >= 0L -> ()
            | _ -> invalidOp "Session context window must be a nonnegative integer."

            let snapshot = root.Deserialize<SessionSnapshot>() |> Option.ofObj |> Option.get

            if snapshot.path_position > snapshot.history_position then
                invalidOp "Session path_position cannot exceed history_position."

            snapshot.question
            |> Option.iter (fun question ->
                let valid maximum (value: string) =
                    not (String.IsNullOrWhiteSpace value)
                    && System.Text.Encoding.UTF8.GetByteCount value <= maximum

                if
                    not (valid 256 question.id)
                    || not (valid Galatea.Runtime.HostExecutionAction.maximumQuestionBytes question.text)
                    || isNull (box question.options)
                    || question.options.Length > 6
                    || List.distinct question.options <> question.options
                    || question.options |> List.exists (valid 256 >> not)
                then
                    invalidOp "Session question is invalid.")

            if
                String.IsNullOrWhiteSpace snapshot.session
                || String.IsNullOrWhiteSpace snapshot.instance
                || snapshot.revision < 0L
            then
                invalidOp "Session snapshot identity or revision is invalid."

            if
                isNull (box snapshot.binding)
                || String.IsNullOrWhiteSpace snapshot.binding.workdir
            then
                invalidOp "Session snapshot binding is invalid."

            if
                snapshot.active_calls
                |> List.exists (fun call ->
                    isNull (box call)
                    || String.IsNullOrWhiteSpace call.call
                    || call.session <> snapshot.session
                    || call.sequence < 0L
                    || call.sequence > position
                    || not (
                        List.contains call.state [ CallRunState.Admitted; CallRunState.Running; CallRunState.Blocked ]
                    ))
            then
                invalidOp "Active Call does not match its Session snapshot."

            if
                (snapshot.active_calls |> List.map _.call |> Set.ofList).Count
                <> snapshot.active_calls.Length
            then
                invalidOp "Duplicate active Call in Session snapshot."

            Ok snapshot
        with failure ->
            Error failure.Message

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

    let decode (root: JsonElement) =
        try
            WireJson.fields "Session page" (set [ "entries"; "cursor" ]) root
            let values = root.GetProperty "entries"

            if values.ValueKind <> JsonValueKind.Array || values.GetArrayLength() > 100 then
                invalidOp "Session entries must be an array of at most 100 items."

            let entries =
                values.EnumerateArray()
                |> Seq.map (fun value ->
                    let snapshot = SessionSnapshot.decode value |> Result.defaultWith invalidOp
                    let priority = value.GetProperty("priority").GetInt64()
                    let lastActivity = value.GetProperty("last_activity").GetInt64()

                    if priority < 0L || priority > 2L || lastActivity < 0L then
                        invalidOp "Invalid Session list ordering."

                    { snapshot = snapshot
                      activity = WireJson.text value "activity"
                      priority = priority
                      last_activity = lastActivity })
                |> Seq.toList

            let ids = entries |> List.map _.snapshot.session |> Set.ofList

            if ids.Count <> entries.Length then
                invalidOp "Duplicate Session list entry."

            let parents =
                entries
                |> List.map (fun entry -> entry.snapshot.session, entry.snapshot.parent)
                |> Map.ofList

            let rec acyclic visited id =
                if Set.contains id visited then
                    invalidOp "Session list contains a parent cycle."

                match Map.tryFind id parents |> Option.flatten with
                | Some parent -> acyclic (Set.add id visited) parent
                | None -> ()

            for id in ids do
                acyclic Set.empty id

            Ok
                { entries = entries
                  cursor = WireJson.optionalText root "cursor" }
        with failure ->
            Error failure.Message
