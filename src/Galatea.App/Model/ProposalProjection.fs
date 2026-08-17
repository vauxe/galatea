namespace Galatea.App

open System
open System.Globalization
open System.Text.Json
open Galatea.Core
open Galatea.Runtime
open Galatea.App.ProviderProtocol

module ProposalProjection =

    [<Literal>]
    let internal replaceProfileToolName = "galatea_replace_profile"

    [<Literal>]
    let internal createGoalToolName = "galatea_create_goal"

    [<Literal>]
    let internal reviseGoalToolName = "galatea_revise_goal"

    [<Literal>]
    let internal changeGoalStatusToolName = "galatea_change_goal_status"

    [<Literal>]
    let internal createMemoryToolName = "galatea_create_memory"

    [<Literal>]
    let internal reviseMemoryToolName = "galatea_revise_memory"

    [<Literal>]
    let internal setMemoryPinToolName = "galatea_set_memory_pin"

    [<Literal>]
    let internal retireMemoryToolName = "galatea_retire_memory"

    [<Literal>]
    let internal retireHistoryToolName = "galatea_retire_history_detail"

    [<Literal>]
    let internal continuationToolName = "galatea_continue"

    let format =
        """Write user-facing replies as ordinary assistant content. Call each offered external tool directly with its native arguments. Do not wrap replies or external calls in another tool.

The galatea_* state functions propose one state change each. They do not execute an external effect. Galatea validates every state function, reply, continuation, and external tool call together and commits the complete proposal atomically. Use only identities and revisions present in the context. A state function may be called more than once only when the calls mutate different existing targets. Galatea derives identities for newly created state.

Call galatea_continue only when it is offered and another internal model turn is required. It is not a user reply. Ordinary assistant content is a reply and must be text because the configured console output is text-only. Empty output is valid when no change or action is warranted."""

    exception private ProjectionFailure of string

    type private ProjectedAction =
        | ReplyMarker
        | Intent of ActionIntent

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

    let private jsonContentPart limits path value =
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
        |> List.mapi (fun index part -> jsonContentPart limits (sprintf "%s[%d]" path index) part)
        |> StateContent.tryCreate limits
        |> require path (fun failure -> sprintf "is invalid: %A" failure)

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

    let private localName index =
        ProposalItemName.tryCreate (sprintf "state_%d" index)
        |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid derived state-change name: %A" failure))

    let private stateChange limits index path tool root =
        let change =
            match tool with
            | value when String.Equals(value, replaceProfileToolName, StringComparison.Ordinal) ->
                allowed path (set [ "expected_revision"; "content" ]) root

                StateChange.ReplaceProfile(
                    required path "expected_revision" root |> revision (path + ".expected_revision"),
                    required path "content" root |> stateContent limits (path + ".content")
                )
            | value when String.Equals(value, createGoalToolName, StringComparison.Ordinal) ->
                allowed path (set [ "content" ]) root

                required path "content" root
                |> stateContent limits (path + ".content")
                |> StateChange.CreateGoal
            | value when String.Equals(value, reviseGoalToolName, StringComparison.Ordinal) ->
                allowed path (set [ "goal_id"; "expected_revision"; "content" ]) root

                StateChange.ReviseGoal(
                    required path "goal_id" root |> goalId (path + ".goal_id"),
                    required path "expected_revision" root |> revision (path + ".expected_revision"),
                    required path "content" root |> stateContent limits (path + ".content")
                )
            | value when String.Equals(value, changeGoalStatusToolName, StringComparison.Ordinal) ->
                allowed path (set [ "goal_id"; "expected_revision"; "status" ]) root

                StateChange.ChangeGoalStatus(
                    required path "goal_id" root |> goalId (path + ".goal_id"),
                    required path "expected_revision" root |> revision (path + ".expected_revision"),
                    required path "status" root |> goalStatus (path + ".status")
                )
            | value when String.Equals(value, createMemoryToolName, StringComparison.Ordinal) ->
                allowed path (set [ "content"; "evidence"; "memory_kind"; "pin" ]) root

                StateChange.CreateMemory(
                    memoryBody limits path root,
                    required path "pin" root |> memoryPin (path + ".pin")
                )
            | value when String.Equals(value, reviseMemoryToolName, StringComparison.Ordinal) ->
                allowed path (set [ "memory_id"; "expected_revision"; "content"; "evidence"; "memory_kind" ]) root

                StateChange.ReviseMemory(
                    required path "memory_id" root |> memoryId (path + ".memory_id"),
                    required path "expected_revision" root |> revision (path + ".expected_revision"),
                    memoryBody limits path root
                )
            | value when String.Equals(value, setMemoryPinToolName, StringComparison.Ordinal) ->
                allowed path (set [ "memory_id"; "expected_revision"; "pin" ]) root

                StateChange.SetMemoryPin(
                    required path "memory_id" root |> memoryId (path + ".memory_id"),
                    required path "expected_revision" root |> revision (path + ".expected_revision"),
                    required path "pin" root |> memoryPin (path + ".pin")
                )
            | value when String.Equals(value, retireMemoryToolName, StringComparison.Ordinal) ->
                allowed path (set [ "memory_id"; "expected_revision" ]) root

                StateChange.RetireMemory(
                    required path "memory_id" root |> memoryId (path + ".memory_id"),
                    required path "expected_revision" root |> revision (path + ".expected_revision")
                )
            | value when String.Equals(value, retireHistoryToolName, StringComparison.Ordinal) ->
                allowed path (set [ "history" ]) root

                let retained =
                    required path "history" root
                    |> arrayValue (path + ".history")
                    |> List.mapi (fun itemIndex item ->
                        let itemPath = sprintf "%s.history[%d]" path itemIndex
                        let itemRoot = objectValue itemPath item
                        allowed itemPath (set [ "id"; "expected_revision" ]) itemRoot

                        HistoryRetention.create
                            (required itemPath "id" itemRoot |> historyId (itemPath + ".id"))
                            (required itemPath "expected_revision" itemRoot
                             |> revision (itemPath + ".expected_revision")))
                    |> RetentionChange.tryCreate 256
                    |> require (path + ".history") (fun failure -> sprintf "is invalid: %A" failure)

                StateChange.RetireHistoryDetail retained
            | _ -> invalidOp "unknown state proposal tool"

        NamedStateChange.create (localName index) change

    let private contentPartSchema =
        """{"oneOf":[{"type":"object","additionalProperties":false,"required":["type","text"],"properties":{"type":{"const":"text"},"text":{"type":"string"}}},{"type":"object","additionalProperties":false,"required":["type","digest","media_type","byte_length"],"properties":{"type":{"const":"media"},"digest":{"type":"string"},"media_type":{"type":"string"},"byte_length":{"type":"integer","minimum":0}}},{"type":"object","additionalProperties":false,"required":["type","digest","media_type","byte_length"],"properties":{"type":{"const":"reference"},"digest":{"type":"string"},"media_type":{"type":"string"},"byte_length":{"type":"integer","minimum":0},"preview":{"type":"string"}}}]}"""

    let private contentSchema =
        """{"type":"array","minItems":1,"items":""" + contentPartSchema + "}"

    let private evidenceSchema =
        """{"type":"array","minItems":1,"items":{"type":"object","additionalProperties":false,"required":["kind","id"],"properties":{"kind":{"enum":["event","history","content"]},"id":{"type":"string"}}}}"""

    let private memoryKindSchema =
        """{"oneOf":[{"type":"object","additionalProperties":false,"required":["kind"],"properties":{"kind":{"enum":["note","direct_statement","observation"]}}},{"type":"object","additionalProperties":false,"required":["kind","confidence","uncertainty"],"properties":{"kind":{"const":"inference"},"confidence":{"type":"number","minimum":0,"maximum":1},"uncertainty":{"type":"string","minLength":1}}},{"type":"object","additionalProperties":false,"required":["kind","scope","known_omissions"],"properties":{"kind":{"const":"summary"},"scope":{"type":"string","minLength":1},"known_omissions":{"type":"string","minLength":1}}}]}"""

    let private goalStatusSchema =
        """{"oneOf":[{"type":"object","additionalProperties":false,"required":["kind"],"properties":{"kind":{"const":"active"}}},{"type":"object","additionalProperties":false,"required":["kind","reason"],"properties":{"kind":{"enum":["deferred","retired"]},"reason":{"type":"string","minLength":1}}},{"type":"object","additionalProperties":false,"required":["kind","reason","evidence"],"properties":{"kind":{"const":"completed"},"reason":{"type":"string","minLength":1},"evidence":"""
        + evidenceSchema
        + "}}]}"

    let private objectSchema requiredFields properties =
        let requiredJson =
            requiredFields |> List.map JsonSerializer.Serialize |> String.concat ","

        let propertiesJson =
            properties
            |> List.map (fun (name, schema) -> JsonSerializer.Serialize(name) + ":" + schema)
            |> String.concat ","

        sprintf
            "{\"type\":\"object\",\"additionalProperties\":false,\"required\":[%s],\"properties\":{%s}}"
            requiredJson
            propertiesJson

    let private stringSchema = "{\"type\":\"string\"}"
    let private revisionSchema = "{\"type\":\"integer\",\"minimum\":0}"
    let private pinSchema = "{\"enum\":[\"pinned\",\"unpinned\"]}"

    let private definition name description requiredFields properties =
        { tool = ToolName name
          description = description
          schema = Some(objectSchema requiredFields properties) }

    let private stateDefinitions =
        [ definition
              replaceProfileToolName
              "Propose replacing the profile at its exact current revision. The proposal is committed atomically."
              [ "expected_revision"; "content" ]
              [ "expected_revision", revisionSchema; "content", contentSchema ]
          definition
              createGoalToolName
              "Propose creating one goal. Galatea derives its identity when the proposal commits."
              [ "content" ]
              [ "content", contentSchema ]
          definition
              reviseGoalToolName
              "Propose replacing one goal's content at its exact current revision."
              [ "goal_id"; "expected_revision"; "content" ]
              [ "goal_id", stringSchema
                "expected_revision", revisionSchema
                "content", contentSchema ]
          definition
              changeGoalStatusToolName
              "Propose changing one goal's status at its exact current revision."
              [ "goal_id"; "expected_revision"; "status" ]
              [ "goal_id", stringSchema
                "expected_revision", revisionSchema
                "status", goalStatusSchema ]
          definition
              createMemoryToolName
              "Propose creating one retained memory. Galatea derives its identity when the proposal commits."
              [ "content"; "evidence"; "memory_kind"; "pin" ]
              [ "content", contentSchema
                "evidence", evidenceSchema
                "memory_kind", memoryKindSchema
                "pin", pinSchema ]
          definition
              reviseMemoryToolName
              "Propose replacing one memory body at its exact current revision."
              [ "memory_id"; "expected_revision"; "content"; "evidence"; "memory_kind" ]
              [ "memory_id", stringSchema
                "expected_revision", revisionSchema
                "content", contentSchema
                "evidence", evidenceSchema
                "memory_kind", memoryKindSchema ]
          definition
              setMemoryPinToolName
              "Propose changing one memory's pin at its exact current revision."
              [ "memory_id"; "expected_revision"; "pin" ]
              [ "memory_id", stringSchema
                "expected_revision", revisionSchema
                "pin", pinSchema ]
          definition
              retireMemoryToolName
              "Propose retiring one memory at its exact current revision."
              [ "memory_id"; "expected_revision" ]
              [ "memory_id", stringSchema; "expected_revision", revisionSchema ]
          definition
              retireHistoryToolName
              "Propose retiring exact history details while retaining their identities and summaries."
              [ "history" ]
              [ "history",
                "{\"type\":\"array\",\"minItems\":1,\"items\":"
                + objectSchema [ "id"; "expected_revision" ] [ "id", stringSchema; "expected_revision", revisionSchema ]
                + "}" ] ]

    let private continuationDefinition =
        definition
            continuationToolName
            "Request another internal model turn with exact private continuation content. This is not a user reply."
            [ "content" ]
            [ "content", contentSchema ]

    let private stateToolNames =
        stateDefinitions
        |> List.map (fun value ->
            let (ToolName name) = value.tool
            name)
        |> Set.ofList

    let internal isReservedToolName (name: string) =
        name.StartsWith("galatea_", StringComparison.Ordinal)

    let private publicationDefinition publication =
        let contract = ToolPublication.contract publication

        { tool = ToolName(contract |> ToolContractKey.name |> NonBlankText.text |> ExactText.value)
          description = publication |> ToolPublication.description |> ExactText.value
          schema = Some(publication |> ToolPublication.inputSchema |> ExactText.value) }

    let internal targetDefinitions allowContinuation publications =
        stateDefinitions
        @ (if allowContinuation then [ continuationDefinition ] else [])
        @ (publications |> List.map publicationDefinition)

    let internal scratchDefinitions publications =
        publications |> List.map publicationDefinition

    let private stateTool name = Set.contains name stateToolNames

    let private toolName publication =
        publication
        |> ToolPublication.contract
        |> ToolContractKey.name
        |> NonBlankText.text
        |> ExactText.value

    let private toolRequest limits path publication (root: JsonElement) =
        let raw = root.GetRawText()

        let input =
            raw
            |> exact limits.maxInlineUtf8Bytes path
            |> AgentContent.Text
            |> List.singleton
            |> StateContent.tryCreate limits
            |> require path (fun failure -> sprintf "is invalid: %A" failure)

        ToolRequest.create (ToolPublication.contract publication) input

    let private replyPart limits path =
        function
        | ContentPart.Text text -> text |> exact limits.maxInlineUtf8Bytes path |> AgentContent.Text
        | ContentPart.Image _
        | ContentPart.Referenced _ -> reject path "reply content must use text parts"

    let private decode
        contentLimits
        proposalLimits
        allowStateChanges
        allowContinuation
        publications
        (response: ModelResponse)
        =
        if isNull (box response) || isNull (box response.parts) then
            Error "provider response is missing"
        elif response.termination = ModelTermination.OutputLimit then
            Error "provider output ended at its output limit"
        else
            try
                let offered =
                    publications
                    |> List.map (fun publication -> toolName publication, publication)
                    |> Map.ofList

                let changes = ResizeArray<NamedStateChange>()
                let actions = ResizeArray<ProjectedAction>()
                let reply = ResizeArray<AgentContent>()
                let mutable hasReply = false
                let mutable stateIndex = 0

                response.parts
                |> List.iteri (fun partIndex part ->
                    let path = sprintf "$.parts[%d]" partIndex

                    match part with
                    | ModelContent content ->
                        if not hasReply then
                            actions.Add ReplyMarker
                            hasReply <- true

                        reply.Add(replyPart contentLimits path content)
                    | ModelToolCall request ->
                        let (ToolName name) = request.tool
                        let (ToolArgs raw) = request.args

                        let root =
                            MachineJson.parseObject (sprintf "tool '%s' arguments" name) raw
                            |> require path id

                        if stateTool name then
                            if not allowStateChanges then
                                reject path (sprintf "selects unavailable state function '%s'" name)

                            changes.Add(stateChange contentLimits stateIndex path name root)
                            stateIndex <- stateIndex + 1
                        elif String.Equals(name, continuationToolName, StringComparison.Ordinal) then
                            if not allowContinuation then
                                reject path "selects unavailable internal continuation"

                            allowed path (set [ "content" ]) root

                            required path "content" root
                            |> stateContent contentLimits (path + ".content")
                            |> ActionIntent.InternalContinuation
                            |> Intent
                            |> actions.Add
                        else
                            match Map.tryFind name offered with
                            | None -> reject path (sprintf "selects unavailable tool '%s'" name)
                            | Some publication ->
                                root
                                |> toolRequest contentLimits (path + ".arguments") publication
                                |> ActionIntent.ToolCall
                                |> Intent
                                |> actions.Add)

                let replyContent =
                    if hasReply then
                        reply
                        |> List.ofSeq
                        |> StateContent.tryCreate contentLimits
                        |> require "$.parts" (fun failure -> sprintf "reply content is invalid: %A" failure)
                        |> Some
                    else
                        None

                let projectedActions =
                    actions
                    |> Seq.map (function
                        | ReplyMarker ->
                            replyContent
                            |> Option.defaultWith (fun () -> invalidOp "reply marker has no content")
                            |> ActionIntent.Reply
                        | Intent action -> action)
                    |> List.ofSeq

                Proposal.tryCreate proposalLimits (List.ofSeq changes) projectedActions
                |> Result.mapError (fun failure -> sprintf "target proposal is invalid: %A" failure)
            with ProjectionFailure failure ->
                Error failure

    let decodeTarget contentLimits proposalLimits allowContinuation publications response =
        decode contentLimits proposalLimits true allowContinuation publications response

    let decodeScratch contentLimits proposalLimits publications response =
        decode contentLimits proposalLimits false false publications response
