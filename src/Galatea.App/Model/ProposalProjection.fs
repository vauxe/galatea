namespace Galatea.App

open System
open System.Text.Json
open Galatea.Core
open Galatea.Runtime
open Galatea.App.ProviderProtocol

module ProposalProjection =

    [<Literal>]
    let toolName = "galatea_transition"

    let format =
        """Call galatea_transition exactly once with one JSON object containing state_changes and actions arrays. The proposal is atomic. Use only identities, revisions, capabilities, tool names, and 64-hex contract digests present in this context.

Every state change requires a unique non-blank name and one type:
- replace_profile: expected_revision, content
- create_goal: content
- revise_goal: goal_id, expected_revision, content
- change_goal_status: goal_id, expected_revision, status
- create_memory: content, evidence, memory_kind, pin
- revise_memory: memory_id, expected_revision, content, evidence, memory_kind
- set_memory_pin: memory_id, expected_revision, pin
- retire_memory: memory_id, expected_revision
- retire_history_detail: history=[{id,expected_revision}]

content is an array of exact parts. A text part is {"type":"text","text":"..."}. A media part is {"type":"media","digest":"64 lowercase hex","media_type":"...","byte_length":N}. A reference part has type reference and the same fields plus optional preview.

evidence is an array of {"kind":"event|history|content","id":"..."}. pin is pinned or unpinned. memory_kind is {"kind":"note|direct_statement|observation"}, {"kind":"inference","confidence":0..1,"uncertainty":"..."}, or {"kind":"summary","scope":"...","known_omissions":"..."}. Goal status is {"kind":"active"}, {"kind":"deferred|retired","reason":"..."}, or {"kind":"completed","reason":"...","evidence":[...]}.

Each action has one type. reply requires content made only of text parts because console output is text-only. internal_continuation accepts exact content. tool requires name, digest, and input, where input is the exact JSON object accepted by that published tool contract. Do not emit an action whose capability is absent. Empty arrays are valid when no change or action is warranted."""

    [<Literal>]
    let private schema =
        """{
  "type": "object",
  "additionalProperties": false,
  "required": ["state_changes", "actions"],
  "properties": {
    "state_changes": {
      "type": "array",
      "items": {
        "type": "object",
        "required": ["name", "type"],
        "properties": {
          "name": {"type": "string", "minLength": 1},
          "type": {
            "type": "string",
            "enum": ["replace_profile", "create_goal", "revise_goal", "change_goal_status", "create_memory", "revise_memory", "set_memory_pin", "retire_memory", "retire_history_detail"]
          }
        }
      }
    },
    "actions": {
      "type": "array",
      "items": {
        "type": "object",
        "required": ["type"],
        "properties": {
          "type": {"type": "string", "enum": ["reply", "internal_continuation", "tool"]},
          "content": {"type": "array", "items": {"type": "object"}},
          "name": {"type": "string"},
          "digest": {"type": "string"},
          "input": {"type": "object"}
        }
      }
    }
  }
}"""

    exception private ProjectionFailure of string

    let private reject path message =
        raise (ProjectionFailure(sprintf "%s %s" path message))

    let private require path mapping =
        function
        | Ok value -> value
        | Error failure -> reject path (mapping failure)

    let private objectValue path (value: JsonElement) =
        if value.ValueKind <> JsonValueKind.Object then
            reject path "must be an object"

        value

    let private arrayValue path (value: JsonElement) =
        if value.ValueKind <> JsonValueKind.Array then
            reject path "must be an array"

        value.EnumerateArray() |> Seq.toList

    let private allowed path fields (value: JsonElement) =
        value
        |> objectValue path
        |> _.EnumerateObject()
        |> Seq.tryFind (fun property -> not (Set.contains property.Name fields))
        |> Option.iter (fun property -> reject path (sprintf "does not accept field '%s'" property.Name))

    let private required path (name: string) (value: JsonElement) =
        match value.TryGetProperty name with
        | true, field -> field
        | false, _ -> reject path (sprintf "requires field '%s'" name)

    let private optional (name: string) (value: JsonElement) =
        match value.TryGetProperty name with
        | true, field -> Some field
        | false, _ -> None

    let private stringValue path (value: JsonElement) =
        if value.ValueKind <> JsonValueKind.String || isNull (value.GetString()) then
            reject path "must be a string"

        value.GetString()

    let private integer64 path (value: JsonElement) =
        let mutable parsed = 0L

        if value.ValueKind <> JsonValueKind.Number || not (value.TryGetInt64(&parsed)) then
            reject path "must be an integer"

        parsed

    let private decimalValue path (value: JsonElement) =
        let mutable parsed = 0M

        if value.ValueKind <> JsonValueKind.Number || not (value.TryGetDecimal(&parsed)) then
            reject path "must be a finite decimal"

        parsed

    let private exact maximum path value =
        ExactText.tryCreate maximum value
        |> require path (fun failure -> sprintf "is invalid: %A" failure)

    let private nonBlank maximum path value =
        value
        |> exact maximum path
        |> NonBlankText.tryCreate
        |> require path (fun failure -> sprintf "is invalid: %A" failure)

    let private revision path value =
        value
        |> integer64 path
        |> Revision.tryCreate
        |> require path (fun failure -> sprintf "is invalid: %A" failure)

    let private contentPart limits path value =
        let root = objectValue path value
        let kind = required path "type" root |> stringValue (path + ".type")

        match kind with
        | "text" ->
            allowed path (set [ "type"; "text" ]) root

            required path "text" root
            |> stringValue (path + ".text")
            |> exact limits.maxInlineUtf8Bytes (path + ".text")
            |> AgentContent.Text
        | "media"
        | "reference" ->
            let accepted =
                if String.Equals(kind, "reference", StringComparison.Ordinal) then
                    set [ "type"; "digest"; "media_type"; "byte_length"; "preview" ]
                else
                    set [ "type"; "digest"; "media_type"; "byte_length" ]

            allowed path accepted root

            let digest =
                required path "digest" root
                |> stringValue (path + ".digest")
                |> ContentDigest.tryParse
                |> require (path + ".digest") (fun failure -> sprintf "is invalid: %A" failure)

            let mediaType =
                required path "media_type" root |> stringValue (path + ".media_type")

            let byteLength =
                required path "byte_length" root |> integer64 (path + ".byte_length")

            let preview =
                if String.Equals(kind, "reference", StringComparison.Ordinal) then
                    optional "preview" root
                    |> Option.map (
                        stringValue (path + ".preview")
                        >> exact limits.maxPreviewUtf8Bytes (path + ".preview")
                    )
                else
                    None

            let reference =
                ExactContentRef.tryCreate digest mediaType byteLength preview
                |> require path (fun failure -> sprintf "is invalid: %A" failure)

            if String.Equals(kind, "media", StringComparison.Ordinal) then
                AgentContent.Media reference
            else
                AgentContent.Reference reference
        | other -> reject (path + ".type") (sprintf "has unsupported value '%s'" other)

    let private stateContent limits path value =
        value
        |> arrayValue path
        |> List.mapi (fun index part -> contentPart limits (sprintf "%s[%d]" path index) part)
        |> StateContent.tryCreate limits
        |> require path (fun failure -> sprintf "is invalid: %A" failure)

    let private replyContent limits path value =
        let content = stateContent limits path value

        content
        |> StateContent.content
        |> List.iteri (fun index ->
            function
            | AgentContent.Text _ -> ()
            | AgentContent.Media _
            | AgentContent.Reference _ -> reject (sprintf "%s[%d].type" path index) "reply content must use text parts")

        content

    let private evidenceReference path value =
        let root = objectValue path value
        allowed path (set [ "kind"; "id" ]) root
        let kind = required path "kind" root |> stringValue (path + ".kind")
        let identity = required path "id" root |> stringValue (path + ".id")

        match kind with
        | "event" ->
            identity
            |> EventId.tryParse
            |> require (path + ".id") (fun failure -> sprintf "is invalid: %A" failure)
            |> EvidenceRef.Event
        | "history" ->
            identity
            |> HistoryId.tryParse
            |> require (path + ".id") (fun failure -> sprintf "is invalid: %A" failure)
            |> EvidenceRef.History
        | "content" ->
            identity
            |> ContentDigest.tryParse
            |> require (path + ".id") (fun failure -> sprintf "is invalid: %A" failure)
            |> EvidenceRef.Content
        | other -> reject (path + ".kind") (sprintf "has unsupported value '%s'" other)

    let private evidence path value =
        value
        |> arrayValue path
        |> List.mapi (fun index item -> evidenceReference (sprintf "%s[%d]" path index) item)
        |> Evidence.tryCreate 64
        |> require path (fun failure -> sprintf "is invalid: %A" failure)

    let private goalStatus path value =
        let root = objectValue path value
        let kind = required path "kind" root |> stringValue (path + ".kind")

        match kind with
        | "active" ->
            allowed path (set [ "kind" ]) root
            GoalStatus.Active
        | "deferred" ->
            allowed path (set [ "kind"; "reason" ]) root

            required path "reason" root
            |> stringValue (path + ".reason")
            |> nonBlank 4096L (path + ".reason")
            |> GoalStatus.Deferred
        | "retired" ->
            allowed path (set [ "kind"; "reason" ]) root

            required path "reason" root
            |> stringValue (path + ".reason")
            |> nonBlank 4096L (path + ".reason")
            |> GoalStatus.Retired
        | "completed" ->
            allowed path (set [ "kind"; "reason"; "evidence" ]) root

            let reason =
                required path "reason" root
                |> stringValue (path + ".reason")
                |> nonBlank 4096L (path + ".reason")

            let retained = required path "evidence" root |> evidence (path + ".evidence")
            GoalStatus.Completed(reason, retained)
        | other -> reject (path + ".kind") (sprintf "has unsupported value '%s'" other)

    let private memoryPin path value =
        match stringValue path value with
        | "unpinned" -> MemoryPin.Unpinned
        | "pinned" -> MemoryPin.Pinned
        | other -> reject path (sprintf "has unsupported value '%s'" other)

    let private memoryKind path value =
        let root = objectValue path value
        let kind = required path "kind" root |> stringValue (path + ".kind")

        match kind with
        | "note" ->
            allowed path (set [ "kind" ]) root
            MemoryKind.Note
        | "direct_statement" ->
            allowed path (set [ "kind" ]) root
            MemoryKind.DirectStatement
        | "observation" ->
            allowed path (set [ "kind" ]) root
            MemoryKind.Observation
        | "inference" ->
            allowed path (set [ "kind"; "confidence"; "uncertainty" ]) root

            let confidence =
                required path "confidence" root
                |> decimalValue (path + ".confidence")
                |> Confidence.tryCreate
                |> require (path + ".confidence") (fun failure -> sprintf "is invalid: %A" failure)

            let uncertainty =
                required path "uncertainty" root
                |> stringValue (path + ".uncertainty")
                |> nonBlank 4096L (path + ".uncertainty")

            MemoryKind.Inference
                { confidence = confidence
                  uncertainty = uncertainty }
        | "summary" ->
            allowed path (set [ "kind"; "scope"; "known_omissions" ]) root

            let scope =
                required path "scope" root
                |> stringValue (path + ".scope")
                |> nonBlank 4096L (path + ".scope")

            let omissions =
                required path "known_omissions" root
                |> stringValue (path + ".known_omissions")
                |> nonBlank 4096L (path + ".known_omissions")

            MemoryKind.Summary
                { scope = scope
                  knownOmissions = omissions }
        | other -> reject (path + ".kind") (sprintf "has unsupported value '%s'" other)

    let private memoryBody limits path root =
        let content =
            required path "content" root |> stateContent limits (path + ".content")

        let retainedEvidence =
            required path "evidence" root |> evidence (path + ".evidence")

        let kind = required path "memory_kind" root |> memoryKind (path + ".memory_kind")
        MemoryBody.create content retainedEvidence kind

    let private goalId path value =
        value
        |> stringValue path
        |> GoalId.tryParse
        |> require path (fun failure -> sprintf "is invalid: %A" failure)

    let private memoryId path value =
        value
        |> stringValue path
        |> MemoryItemId.tryParse
        |> require path (fun failure -> sprintf "is invalid: %A" failure)

    let private historyId path value =
        value
        |> stringValue path
        |> HistoryId.tryParse
        |> require path (fun failure -> sprintf "is invalid: %A" failure)

    let private namedStateChange limits path value =
        let root = objectValue path value
        let kind = required path "type" root |> stringValue (path + ".type")

        let name =
            required path "name" root
            |> stringValue (path + ".name")
            |> ProposalItemName.tryCreate
            |> require (path + ".name") (fun failure -> sprintf "is invalid: %A" failure)

        let change =
            match kind with
            | "replace_profile" ->
                allowed path (set [ "name"; "type"; "expected_revision"; "content" ]) root

                StateChange.ReplaceProfile(
                    required path "expected_revision" root |> revision (path + ".expected_revision"),
                    required path "content" root |> stateContent limits (path + ".content")
                )
            | "create_goal" ->
                allowed path (set [ "name"; "type"; "content" ]) root

                required path "content" root
                |> stateContent limits (path + ".content")
                |> StateChange.CreateGoal
            | "revise_goal" ->
                allowed path (set [ "name"; "type"; "goal_id"; "expected_revision"; "content" ]) root

                StateChange.ReviseGoal(
                    required path "goal_id" root |> goalId (path + ".goal_id"),
                    required path "expected_revision" root |> revision (path + ".expected_revision"),
                    required path "content" root |> stateContent limits (path + ".content")
                )
            | "change_goal_status" ->
                allowed path (set [ "name"; "type"; "goal_id"; "expected_revision"; "status" ]) root

                StateChange.ChangeGoalStatus(
                    required path "goal_id" root |> goalId (path + ".goal_id"),
                    required path "expected_revision" root |> revision (path + ".expected_revision"),
                    required path "status" root |> goalStatus (path + ".status")
                )
            | "create_memory" ->
                allowed path (set [ "name"; "type"; "content"; "evidence"; "memory_kind"; "pin" ]) root

                StateChange.CreateMemory(
                    memoryBody limits path root,
                    required path "pin" root |> memoryPin (path + ".pin")
                )
            | "revise_memory" ->
                allowed
                    path
                    (set
                        [ "name"
                          "type"
                          "memory_id"
                          "expected_revision"
                          "content"
                          "evidence"
                          "memory_kind" ])
                    root

                StateChange.ReviseMemory(
                    required path "memory_id" root |> memoryId (path + ".memory_id"),
                    required path "expected_revision" root |> revision (path + ".expected_revision"),
                    memoryBody limits path root
                )
            | "set_memory_pin" ->
                allowed path (set [ "name"; "type"; "memory_id"; "expected_revision"; "pin" ]) root

                StateChange.SetMemoryPin(
                    required path "memory_id" root |> memoryId (path + ".memory_id"),
                    required path "expected_revision" root |> revision (path + ".expected_revision"),
                    required path "pin" root |> memoryPin (path + ".pin")
                )
            | "retire_memory" ->
                allowed path (set [ "name"; "type"; "memory_id"; "expected_revision" ]) root

                StateChange.RetireMemory(
                    required path "memory_id" root |> memoryId (path + ".memory_id"),
                    required path "expected_revision" root |> revision (path + ".expected_revision")
                )
            | "retire_history_detail" ->
                allowed path (set [ "name"; "type"; "history" ]) root

                let retained =
                    required path "history" root
                    |> arrayValue (path + ".history")
                    |> List.mapi (fun index item ->
                        let itemPath = sprintf "%s.history[%d]" path index
                        let itemRoot = objectValue itemPath item
                        allowed itemPath (set [ "id"; "expected_revision" ]) itemRoot

                        HistoryRetention.create
                            (required itemPath "id" itemRoot |> historyId (itemPath + ".id"))
                            (required itemPath "expected_revision" itemRoot
                             |> revision (itemPath + ".expected_revision")))
                    |> RetentionChange.tryCreate 256
                    |> require (path + ".history") (fun failure -> sprintf "is invalid: %A" failure)

                StateChange.RetireHistoryDetail retained
            | other -> reject (path + ".type") (sprintf "has unsupported value '%s'" other)

        NamedStateChange.create name change

    let private action limits contracts path value =
        let root = objectValue path value
        let kind = required path "type" root |> stringValue (path + ".type")

        match kind with
        | "reply" ->
            allowed path (set [ "type"; "content" ]) root

            required path "content" root
            |> replyContent limits (path + ".content")
            |> ActionIntent.Reply
        | "internal_continuation" ->
            allowed path (set [ "type"; "content" ]) root

            required path "content" root
            |> stateContent limits (path + ".content")
            |> ActionIntent.InternalContinuation
        | "tool" ->
            allowed path (set [ "type"; "name"; "digest"; "input" ]) root
            let name = required path "name" root |> stringValue (path + ".name")
            let digest = required path "digest" root |> stringValue (path + ".digest")

            let contract =
                Map.tryFind (name, digest) contracts
                |> Option.defaultWith (fun () -> reject path "selects an unavailable tool contract")

            let input = required path "input" root |> objectValue (path + ".input")
            let raw = input.GetRawText()

            let content =
                raw
                |> exact limits.maxInlineUtf8Bytes (path + ".input")
                |> AgentContent.Text
                |> List.singleton
                |> StateContent.tryCreate limits
                |> require (path + ".input") (fun failure -> sprintf "is invalid: %A" failure)

            ToolRequest.create contract content |> ActionIntent.ToolCall
        | other -> reject (path + ".type") (sprintf "has unsupported value '%s'" other)

    let definition =
        { tool = ToolName toolName
          description =
            "Commit exactly one complete Galatea proposal. Follow the proposal_format in the target context. "
            + "State changes and actions are atomic; tool actions must use an offered name and contract digest."
          schema = Some schema }

    let decode contentLimits proposalLimits publications raw =
        match MachineJson.parseObject "target proposal" raw with
        | Error failure -> Error failure
        | Ok root ->
            try
                allowed "$" (set [ "state_changes"; "actions" ]) root

                let contracts =
                    publications
                    |> List.map (fun publication ->
                        let contract = ToolPublication.contract publication

                        (contract |> ToolContractKey.name |> NonBlankText.text |> ExactText.value,
                         contract |> ToolContractKey.digest |> ContentDigest.toText),
                        contract)
                    |> Map.ofList

                let stateChanges =
                    required "$" "state_changes" root
                    |> arrayValue "$.state_changes"
                    |> List.mapi (fun index item ->
                        namedStateChange contentLimits (sprintf "$.state_changes[%d]" index) item)

                let actions =
                    required "$" "actions" root
                    |> arrayValue "$.actions"
                    |> List.mapi (fun index item -> action contentLimits contracts (sprintf "$.actions[%d]" index) item)

                Proposal.tryCreate proposalLimits stateChanges actions
                |> Result.mapError (fun failure -> sprintf "target proposal is invalid: %A" failure)
            with ProjectionFailure failure ->
                Error failure
