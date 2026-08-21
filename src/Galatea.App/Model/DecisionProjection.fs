namespace Galatea.App

open System
open System.Globalization
open System.Text.Json
open Galatea.Core
open Galatea.App.ProviderProtocol

module DecisionProjection =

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
    let internal scheduleReminderToolName = "galatea_schedule_reminder"

    [<Literal>]
    let internal cancelReminderToolName = "galatea_cancel_reminder"

    [<Literal>]
    let internal continuationToolName = "galatea_continue"

    let format =
        """Write user-facing replies as ordinary assistant content. Call each offered external tool directly with its native arguments.

Each galatea_* function contributes one effect. Galatea validates every state change, reminder, reply, continuation, and external tool call together and commits the complete decision atomically. Use only identities present in the context. A state function may be called more than once only when the calls mutate different existing targets. Galatea derives identities for newly created state and reminders.

Call galatea_continue only when it is offered and another internal model turn is required. Its content stays internal. Ordinary assistant content is a reply and must be text because the configured console output is text-only. Empty output is valid when no effect is required."""

    exception private ProjectionFailure of string

    type private ProjectedEffect =
        | ReplyMarker
        | Direct of Effect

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

    let private integer32 path value =
        let parsed = integer64 path value

        if parsed < int64 Int32.MinValue || parsed > int64 Int32.MaxValue then
            reject path "must fit a signed 32-bit integer"

        int parsed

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

    let private enumValue path choices value =
        let text = stringValue path value

        choices
        |> List.tryPick (fun (expected, mapped) ->
            if String.Equals(text, expected, StringComparison.Ordinal) then
                Some mapped
            else
                None)
        |> Option.defaultWith (fun () -> reject path (sprintf "has unsupported value '%s'" text))

    let private reminderSchedule path value =
        let root = objectValue path value
        let kind = required path "kind" root |> stringValue (path + ".kind")

        match kind with
        | "absolute" ->
            allowed path (set [ "kind"; "at" ]) root

            required path "at" root
            |> integer64 (path + ".at")
            |> Instant
            |> ReminderScheduleRequest.Absolute
        | "relative" ->
            allowed path (set [ "kind"; "after_ms" ]) root
            let delay = required path "after_ms" root |> integer64 (path + ".after_ms")

            if delay < 0L then
                reject (path + ".after_ms") "must be non-negative"

            ReminderScheduleRequest.Relative delay
        | "elapsed" ->
            allowed path (set [ "kind"; "every_ms" ]) root
            let interval = required path "every_ms" root |> integer64 (path + ".every_ms")

            if interval <= 0L then
                reject (path + ".every_ms") "must be positive"

            ReminderScheduleRequest.Elapsed interval
        | "calendar" ->
            allowed path (set [ "kind"; "first_local"; "time_zone"; "months"; "days"; "skipped"; "repeated" ]) root

            let localText =
                required path "first_local" root |> stringValue (path + ".first_local")

            let mutable local = DateTime.MinValue

            if
                not (
                    DateTime.TryParseExact(
                        localText,
                        "yyyy-MM-dd'T'HH:mm:ss.fff",
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.None,
                        &local
                    )
                )
            then
                reject (path + ".first_local") "must use yyyy-MM-ddTHH:mm:ss.fff without an offset"

            let step =
                ReminderCalendarStep.tryCreate
                    (required path "months" root |> integer32 (path + ".months"))
                    (required path "days" root |> integer32 (path + ".days"))
                |> require path (fun failure -> sprintf "has an invalid step: %A" failure)

            let skipped =
                required path "skipped" root
                |> enumValue
                    (path + ".skipped")
                    [ "offset_before", ReminderSkippedTimeResolution.OffsetBefore
                      "offset_after", ReminderSkippedTimeResolution.OffsetAfter ]

            let repeated =
                required path "repeated" root
                |> enumValue
                    (path + ".repeated")
                    [ "earlier", ReminderRepeatedTimeResolution.Earlier
                      "later", ReminderRepeatedTimeResolution.Later ]

            ReminderCalendarRule.tryCreate
                (DateTime.SpecifyKind(local, DateTimeKind.Unspecified))
                (required path "time_zone" root |> stringValue (path + ".time_zone"))
                step
                skipped
                repeated
            |> require path (fun failure -> sprintf "is invalid: %A" failure)
            |> ReminderScheduleRequest.Calendar
        | other -> reject (path + ".kind") (sprintf "has unsupported value '%s'" other)

    let private reminderEffect limits path tool root =
        match tool with
        | value when String.Equals(value, scheduleReminderToolName, StringComparison.Ordinal) ->
            allowed path (set [ "schedule"; "content" ]) root

            Effect.ScheduleReminder(
                required path "schedule" root |> reminderSchedule (path + ".schedule"),
                required path "content" root |> stateContent limits (path + ".content")
            )
        | value when String.Equals(value, cancelReminderToolName, StringComparison.Ordinal) ->
            allowed path (set [ "reminder_id" ]) root

            required path "reminder_id" root
            |> stringValue (path + ".reminder_id")
            |> ReminderId.tryParse
            |> require (path + ".reminder_id") (fun failure -> sprintf "is invalid: %A" failure)
            |> Effect.CancelReminder
        | _ -> invalidOp "unknown reminder effect tool"

    let private stateEffect limits path tool root =
        match tool with
        | value when String.Equals(value, replaceProfileToolName, StringComparison.Ordinal) ->
            allowed path (set [ "content" ]) root

            required path "content" root
            |> stateContent limits (path + ".content")
            |> Effect.ReplaceProfile
        | value when String.Equals(value, createGoalToolName, StringComparison.Ordinal) ->
            allowed path (set [ "content" ]) root

            required path "content" root
            |> stateContent limits (path + ".content")
            |> Effect.CreateGoal
        | value when String.Equals(value, reviseGoalToolName, StringComparison.Ordinal) ->
            allowed path (set [ "goal_id"; "content" ]) root

            Effect.ReviseGoal(
                required path "goal_id" root |> goalId (path + ".goal_id"),
                required path "content" root |> stateContent limits (path + ".content")
            )
        | value when String.Equals(value, changeGoalStatusToolName, StringComparison.Ordinal) ->
            allowed path (set [ "goal_id"; "status" ]) root

            Effect.ChangeGoalStatus(
                required path "goal_id" root |> goalId (path + ".goal_id"),
                required path "status" root |> goalStatus (path + ".status")
            )
        | value when String.Equals(value, createMemoryToolName, StringComparison.Ordinal) ->
            allowed path (set [ "content"; "evidence"; "memory_kind"; "pin" ]) root

            Effect.CreateMemory(memoryBody limits path root, required path "pin" root |> memoryPin (path + ".pin"))
        | value when String.Equals(value, reviseMemoryToolName, StringComparison.Ordinal) ->
            allowed path (set [ "memory_id"; "content"; "evidence"; "memory_kind" ]) root

            Effect.ReviseMemory(
                required path "memory_id" root |> memoryId (path + ".memory_id"),
                memoryBody limits path root
            )
        | value when String.Equals(value, setMemoryPinToolName, StringComparison.Ordinal) ->
            allowed path (set [ "memory_id"; "pin" ]) root

            Effect.SetMemoryPin(
                required path "memory_id" root |> memoryId (path + ".memory_id"),
                required path "pin" root |> memoryPin (path + ".pin")
            )
        | value when String.Equals(value, retireMemoryToolName, StringComparison.Ordinal) ->
            allowed path (set [ "memory_id" ]) root

            required path "memory_id" root
            |> memoryId (path + ".memory_id")
            |> Effect.RetireMemory
        | _ -> invalidOp "unknown state effect tool"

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
    let private pinSchema = "{\"enum\":[\"pinned\",\"unpinned\"]}"

    let private reminderScheduleSchema =
        """{"oneOf":[{"type":"object","additionalProperties":false,"required":["kind","at"],"properties":{"kind":{"const":"absolute"},"at":{"type":"integer"}}},{"type":"object","additionalProperties":false,"required":["kind","after_ms"],"properties":{"kind":{"const":"relative"},"after_ms":{"type":"integer","minimum":0}}},{"type":"object","additionalProperties":false,"required":["kind","every_ms"],"properties":{"kind":{"const":"elapsed"},"every_ms":{"type":"integer","minimum":1}}},{"type":"object","additionalProperties":false,"required":["kind","first_local","time_zone","months","days","skipped","repeated"],"properties":{"kind":{"const":"calendar"},"first_local":{"type":"string"},"time_zone":{"type":"string","minLength":1},"months":{"type":"integer","minimum":0},"days":{"type":"integer","minimum":0},"skipped":{"enum":["offset_before","offset_after"]},"repeated":{"enum":["earlier","later"]}}}]}"""

    let private definition name description requiredFields properties =
        { tool = ToolName name
          description = description
          schema = Some(objectSchema requiredFields properties) }

    let private stateDefinitions =
        [ definition
              replaceProfileToolName
              "Replace the profile when the decision commits."
              [ "content" ]
              [ "content", contentSchema ]
          definition
              createGoalToolName
              "Create one goal. Galatea derives its identity when the decision commits."
              [ "content" ]
              [ "content", contentSchema ]
          definition
              reviseGoalToolName
              "Replace one goal's content."
              [ "goal_id"; "content" ]
              [ "goal_id", stringSchema; "content", contentSchema ]
          definition
              changeGoalStatusToolName
              "Change one goal's status."
              [ "goal_id"; "status" ]
              [ "goal_id", stringSchema; "status", goalStatusSchema ]
          definition
              createMemoryToolName
              "Create one retained memory. Galatea derives its identity when the decision commits."
              [ "content"; "evidence"; "memory_kind"; "pin" ]
              [ "content", contentSchema
                "evidence", evidenceSchema
                "memory_kind", memoryKindSchema
                "pin", pinSchema ]
          definition
              reviseMemoryToolName
              "Replace one memory body."
              [ "memory_id"; "content"; "evidence"; "memory_kind" ]
              [ "memory_id", stringSchema
                "content", contentSchema
                "evidence", evidenceSchema
                "memory_kind", memoryKindSchema ]
          definition
              setMemoryPinToolName
              "Change one memory's pin."
              [ "memory_id"; "pin" ]
              [ "memory_id", stringSchema; "pin", pinSchema ]
          definition retireMemoryToolName "Retire one memory." [ "memory_id" ] [ "memory_id", stringSchema ] ]

    let private continuationDefinition =
        definition
            continuationToolName
            "Request another internal model turn with exact private continuation content."
            [ "content" ]
            [ "content", contentSchema ]

    let private reminderDefinitions =
        [ definition
              scheduleReminderToolName
              "Schedule content to return to this thread as a future event."
              [ "schedule"; "content" ]
              [ "schedule", reminderScheduleSchema; "content", contentSchema ]
          definition
              cancelReminderToolName
              "Cancel future delivery of one active reminder."
              [ "reminder_id" ]
              [ "reminder_id", stringSchema ] ]

    let private stateToolNames =
        stateDefinitions
        |> List.map (fun value ->
            let (ToolName name) = value.tool
            name)
        |> Set.ofList

    let private reminderToolNames =
        reminderDefinitions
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

    let internal targetDefinitions allowState allowReminders allowContinuation publications =
        (if allowState then stateDefinitions else [])
        @ (if allowReminders then reminderDefinitions else [])
        @ (if allowContinuation then [ continuationDefinition ] else [])
        @ (publications |> List.map publicationDefinition)
        |> List.sortBy (fun definition ->
            let (ToolName name) = definition.tool
            name)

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
        decisionLimits
        allowStateEffects
        allowReminders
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

                let effects = ResizeArray<ProjectedEffect>()
                let reply = ResizeArray<AgentContent>()
                let mutable hasReply = false

                response.parts
                |> List.iteri (fun partIndex part ->
                    let path = sprintf "$.parts[%d]" partIndex

                    match part with
                    | ModelContent content ->
                        if not hasReply then
                            effects.Add ReplyMarker
                            hasReply <- true

                        reply.Add(replyPart contentLimits path content)
                    | ModelToolCall request ->
                        let (ToolName name) = request.tool
                        let (ToolArgs raw) = request.args

                        let root =
                            MachineJson.parseObject (sprintf "tool '%s' arguments" name) raw
                            |> require path id

                        if stateTool name then
                            if not allowStateEffects then
                                reject path (sprintf "selects unavailable state function '%s'" name)

                            stateEffect contentLimits path name root |> Direct |> effects.Add
                        elif Set.contains name reminderToolNames then
                            if not allowReminders then
                                reject path (sprintf "selects unavailable reminder function '%s'" name)

                            reminderEffect contentLimits path name root |> Direct |> effects.Add
                        elif String.Equals(name, continuationToolName, StringComparison.Ordinal) then
                            if not allowContinuation then
                                reject path "selects unavailable internal continuation"

                            allowed path (set [ "content" ]) root

                            required path "content" root
                            |> stateContent contentLimits (path + ".content")
                            |> Effect.Continue
                            |> Direct
                            |> effects.Add
                        else
                            match Map.tryFind name offered with
                            | None -> reject path (sprintf "selects unavailable tool '%s'" name)
                            | Some publication ->
                                root
                                |> toolRequest contentLimits (path + ".arguments") publication
                                |> Effect.CallTool
                                |> Direct
                                |> effects.Add)

                let replyContent =
                    if hasReply then
                        reply
                        |> List.ofSeq
                        |> StateContent.tryCreate contentLimits
                        |> require "$.parts" (fun failure -> sprintf "reply content is invalid: %A" failure)
                        |> Some
                    else
                        None

                let projectedEffects =
                    effects
                    |> Seq.map (function
                        | ReplyMarker ->
                            replyContent
                            |> Option.defaultWith (fun () -> invalidOp "reply marker has no content")
                            |> Effect.Reply
                        | Direct effect -> effect)
                    |> List.ofSeq

                Decision.tryCreate decisionLimits projectedEffects
                |> Result.mapError (fun failure -> sprintf "target decision is invalid: %A" failure)
            with ProjectionFailure failure ->
                Error failure

    let decodeTarget contentLimits decisionLimits allowState allowReminders allowContinuation publications response =
        decode contentLimits decisionLimits allowState allowReminders allowContinuation publications response
