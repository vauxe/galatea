namespace Galatea.App

open System
open System.Globalization
open System.Text.Json
open System.Text.Json.Serialization
open System.Threading
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

module internal SubagentTool =

    [<Literal>]
    let authority = "galatea.subagent"

    let private implementation =
        ContentDigest.compute 256L (Utf8.encode "galatea-subagent-v1")
        |> Result.defaultWith (fun failure ->
            invalidOp (sprintf "could not identify the subagent implementation: %A" failure))

    type private StartRequest =
        { initial: StateContent
          tools: ToolContractKey list
          maximumTurns: int
          maximumActionsPerTurn: int
          maximumDurationMilliseconds: int64 }

    [<RequireQualifiedAccess>]
    type private ParsedRequest =
        | Start of StartRequest
        | Steer of SubagentId * StateContent
        | Cancel of SubagentId

    let private exact maximum value =
        ExactText.tryCreate maximum value
        |> Result.mapError (fun failure -> sprintf "subagent text is invalid: %A" failure)

    let private stateContent limits parts =
        StateContent.tryCreate limits parts
        |> Result.mapError (fun failure -> sprintf "subagent content is invalid: %A" failure)

    let private oneText limits value =
        exact limits.maxInlineUtf8Bytes value
        |> Result.bind (AgentContent.Text >> List.singleton >> stateContent limits)

    let private singleText = ToolJson.singleText "subagent"
    let private unknownField = ToolJson.unknownField
    let private required = ToolJson.required "subagent"
    let private stringValue = ToolJson.stringValue "subagent "
    let private integer64 = ToolJson.integer64 "subagent "
    let private integer32 = ToolJson.integer32 "subagent "
    let private optional = ToolJson.optional

    let private stringArray name (value: JsonElement) =
        if value.ValueKind <> JsonValueKind.Array then
            Error(sprintf "subagent field '%s' must be an array" name)
        else
            let values = ResizeArray<string>()
            let mutable failure = None

            for item in value.EnumerateArray() do
                match failure, stringValue name item with
                | None, Ok text -> values.Add text
                | None, Error reason -> failure <- Some reason
                | Some _, _ -> ()

            match failure with
            | Some reason -> Error reason
            | None -> Ok(List.ofSeq values)

    let private publicationName publication =
        publication
        |> ToolPublication.contract
        |> ToolContractKey.name
        |> NonBlankText.text
        |> ExactText.value

    let private parseHandle value =
        SubagentId.tryParse value
        |> Result.mapError (fun _ -> "subagent field 'handle' is invalid")

    let private parseStart limits byName root =
        let allowed =
            Set.ofList
                [ "operation"
                  "prompt"
                  "material"
                  "tools"
                  "maximum_turns"
                  "maximum_actions_per_turn"
                  "maximum_duration_ms" ]

        match unknownField allowed root with
        | Some field -> Error(sprintf "subagent start does not accept field '%s'" field)
        | None ->
            match
                required "prompt" root |> Result.bind (stringValue "prompt"),
                optional "material" stringArray root,
                optional "tools" stringArray root,
                optional "maximum_turns" integer32 root,
                optional "maximum_actions_per_turn" integer32 root,
                optional "maximum_duration_ms" integer64 root
            with
            | Ok prompt, Ok material, Ok toolNames, Ok turns, Ok actions, Ok duration ->
                let selectedNames = toolNames |> Option.defaultValue []

                let rec resolve collected =
                    function
                    | [] -> Ok(List.rev collected)
                    | name :: tail ->
                        match Map.tryFind name byName with
                        | None -> Error(sprintf "subagent tool '%s' is not in the host child surface" name)
                        | Some publication -> resolve (ToolPublication.contract publication :: collected) tail

                let contentParts =
                    prompt :: (material |> Option.defaultValue [])
                    |> List.map (fun value -> exact (SubagentLimits.content limits).maxInlineUtf8Bytes value)

                let rec collectParts collected =
                    function
                    | [] ->
                        collected
                        |> List.rev
                        |> List.map AgentContent.Text
                        |> stateContent (SubagentLimits.content limits)
                    | Ok value :: tail -> collectParts (value :: collected) tail
                    | Error failure :: _ -> Error failure

                match resolve [] selectedNames, collectParts [] contentParts with
                | Ok tools, Ok initial ->
                    Ok(
                        ParsedRequest.Start
                            { initial = initial
                              tools = tools
                              maximumTurns = turns |> Option.defaultValue (SubagentLimits.maximumTurns limits)
                              maximumActionsPerTurn =
                                actions |> Option.defaultValue (SubagentLimits.maximumActionsPerTurn limits)
                              maximumDurationMilliseconds =
                                duration
                                |> Option.defaultValue (SubagentLimits.maximumDurationMilliseconds limits) }
                    )
                | Error failure, _
                | _, Error failure -> Error failure
            | Error failure, _, _, _, _, _
            | _, Error failure, _, _, _, _
            | _, _, Error failure, _, _, _
            | _, _, _, Error failure, _, _
            | _, _, _, _, Error failure, _
            | _, _, _, _, _, Error failure -> Error failure

    let private parseSteer limits root =
        match unknownField (Set.ofList [ "operation"; "handle"; "message" ]) root with
        | Some field -> Error(sprintf "subagent steer does not accept field '%s'" field)
        | None ->
            match
                required "handle" root
                |> Result.bind (stringValue "handle")
                |> Result.bind parseHandle,
                required "message" root |> Result.bind (stringValue "message")
            with
            | Ok handle, Ok message ->
                oneText (SubagentLimits.content limits) message
                |> Result.map (fun content -> ParsedRequest.Steer(handle, content))
            | Error failure, _
            | _, Error failure -> Error failure

    let private parseCancel root =
        match unknownField (Set.ofList [ "operation"; "handle" ]) root with
        | Some field -> Error(sprintf "subagent cancel does not accept field '%s'" field)
        | None ->
            required "handle" root
            |> Result.bind (stringValue "handle")
            |> Result.bind parseHandle
            |> Result.map ParsedRequest.Cancel

    let private parse limits publications input =
        let byName =
            publications
            |> List.map (fun value -> publicationName value, value)
            |> Map.ofList

        singleText input
        |> Result.bind (MachineJson.parseObject "subagent arguments")
        |> Result.bind (fun root ->
            required "operation" root
            |> Result.bind (stringValue "operation")
            |> Result.bind (fun operation ->
                match operation with
                | "start" -> parseStart limits byName root
                | "steer" -> parseSteer limits root
                | "cancel" -> parseCancel root
                | _ -> Error "subagent operation must be start, steer, or cancel"))

    let private resultContent maximum contentLimits value =
        ToolResult.text maximum contentLimits "{\"status\":\"unavailable\"}" value

    let private diagnostic = ToolResult.diagnostic

    let private handleContent maximum contentLimits subagent =
        JsonSerializer.Serialize {| handle = subagent |> Subagent.id |> SubagentId.toText |}
        |> resultContent maximum contentLimits

    let private startResult maximum contentLimits subagent disposition =
        let status =
            match disposition with
            | SubagentWriteDisposition.Created -> "started"
            | SubagentWriteDisposition.Existing -> "existing"

        JsonSerializer.Serialize
            {| status = status
               handle = subagent |> Subagent.id |> SubagentId.toText
               child_thread = subagent |> Subagent.childThread |> ThreadContext.id |> ThreadId.toText |}
        |> resultContent maximum contentLimits

    let private commandResult maximum contentLimits command disposition =
        let operation =
            match SubagentCommand.kind command with
            | SubagentCommandKind.Steer -> "steer"
            | SubagentCommandKind.Cancel -> "cancel"

        let outcome =
            match SubagentCommand.outcome command with
            | SubagentCommandOutcome.Accepted -> "accepted"
            | SubagentCommandOutcome.Inactive -> "inactive"

        let replayed = disposition = SubagentWriteDisposition.Existing

        JsonSerializer.Serialize
            {| status = outcome
               operation = operation
               handle = command |> SubagentCommand.subagent |> SubagentId.toText
               replayed = replayed |}
        |> resultContent maximum contentLimits

    let private uncertain =
        function
        | SubagentFailure.StorageFailure _
        | SubagentFailure.CorruptStore _
        | SubagentFailure.Admission(AdmissionFailure.StorageFailure _)
        | SubagentFailure.Admission(AdmissionFailure.CorruptStore _)
        | SubagentFailure.Thread(ThreadFailure.StorageFailure _)
        | SubagentFailure.Thread(ThreadFailure.CorruptStore _) -> true
        | _ -> false

    let private invokeResult maximum contentLimits =
        function
        | Ok result -> result
        | Error(failure: SubagentError) when uncertain failure.reason ->
            ToolInvocation.Uncertain(
                diagnostic maximum contentLimits "uncertain" (sprintf "%A" failure.reason),
                Some ResourceUsage.zero
            )
        | Error failure ->
            ToolInvocation.Refused(
                diagnostic maximum contentLimits "refused" (sprintf "%A" failure.reason),
                Some ResourceUsage.zero
            )

    let private adapter
        limits
        publications
        model
        environment
        workingDirectory
        agent
        dispatcher
        clock
        maximum
        contentLimits
        =
        let prepare input =
            match parse limits publications input with
            | Error failure -> Error(diagnostic maximum contentLimits "refused" failure)
            | Ok parsed ->
                Ok(fun request (_: CancellationToken) ->
                    task {
                        let attempt = ToolInvocationRequest.attempt request

                        return
                            match parsed with
                            | ParsedRequest.Start startRequest ->
                                let result =
                                    SubagentRecords.start
                                        limits
                                        dispatcher
                                        attempt
                                        { initial = startRequest.initial
                                          tools = startRequest.tools
                                          model = model
                                          environment = environment
                                          workingDirectory = workingDirectory
                                          maximumTurns = startRequest.maximumTurns
                                          maximumActionsPerTurn = startRequest.maximumActionsPerTurn
                                          maximumDurationMilliseconds = startRequest.maximumDurationMilliseconds
                                          createdAt = clock () }
                                    |> Result.map (fun started ->
                                        let subagent = SubagentStartResult.subagent started

                                        ToolInvocation.ReturnedOpen(
                                            startResult
                                                maximum
                                                contentLimits
                                                subagent
                                                (SubagentStartResult.disposition started),
                                            Some(handleContent maximum contentLimits subagent),
                                            Some ResourceUsage.zero
                                        ))

                                invokeResult maximum contentLimits result
                            | ParsedRequest.Steer(subagentId, message) ->
                                SubagentRecords.steer limits dispatcher attempt subagentId message (clock ())
                                |> Result.map (fun written ->
                                    ToolInvocation.Completed(
                                        commandResult
                                            maximum
                                            contentLimits
                                            (SubagentCommandResult.command written)
                                            (SubagentCommandResult.disposition written),
                                        Some ResourceUsage.zero
                                    ))
                                |> invokeResult maximum contentLimits
                            | ParsedRequest.Cancel subagentId ->
                                SubagentRecords.cancel limits dispatcher attempt subagentId (clock ())
                                |> Result.map (fun written ->
                                    ToolInvocation.Completed(
                                        commandResult
                                            maximum
                                            contentLimits
                                            (SubagentCommandResult.command written)
                                            (SubagentCommandResult.disposition written),
                                        Some ResourceUsage.zero
                                    ))
                                |> invokeResult maximum contentLimits
                    })

        let reconcile request (_: CancellationToken) =
            task {
                let attempt = request |> ToolRecoveryRequest.attempt
                let actionId = ActionAttempt.action attempt

                match parse limits publications (ActionAttempt.request attempt) with
                | Error failure ->
                    return
                        ToolReconciliation.ProvenStopped(
                            diagnostic maximum contentLimits "refused" failure,
                            Some ResourceUsage.zero
                        )
                | Ok(ParsedRequest.Start _) ->
                    match SubagentRecords.tryOpenByStartAction limits agent actionId with
                    | Error failure ->
                        return
                            ToolReconciliation.StillUnknown(
                                Some(diagnostic maximum contentLimits "uncertain" (sprintf "%A" failure.reason)),
                                None
                            )
                    | Ok None ->
                        return
                            ToolReconciliation.StillUnknown(
                                Some(diagnostic maximum contentLimits "uncertain" "start record is absent"),
                                None
                            )
                    | Ok(Some subagent) ->
                        match Subagent.terminal subagent with
                        | Some(_, evidence, _) ->
                            return ToolReconciliation.ProvenStopped(evidence, Some ResourceUsage.zero)
                        | None ->
                            return
                                ToolReconciliation.StillRunning(
                                    Some(handleContent maximum contentLimits subagent),
                                    Some ResourceUsage.zero
                                )
                | Ok(ParsedRequest.Steer _)
                | Ok(ParsedRequest.Cancel _) ->
                    match SubagentRecords.tryCommand limits agent actionId with
                    | Error failure ->
                        return
                            ToolReconciliation.StillUnknown(
                                Some(diagnostic maximum contentLimits "uncertain" (sprintf "%A" failure.reason)),
                                None
                            )
                    | Ok None ->
                        return
                            ToolReconciliation.StillUnknown(
                                Some(diagnostic maximum contentLimits "uncertain" "command record is absent"),
                                None
                            )
                    | Ok(Some command) ->
                        return
                            ToolReconciliation.ProvenStopped(
                                commandResult maximum contentLimits command SubagentWriteDisposition.Existing,
                                Some ResourceUsage.zero
                            )
            }

        ToolAdapter.create implementation prepare reconcile

    let private bindingCredential limits model environment workingDirectory publications =
        let baseFields =
            [ "galatea-subagent-binding-v1"
              ModelBinding.provider model
              ModelBinding.account model
              ModelBinding.model model
              ModelBinding.transport model
              ModelBinding.credentialBinding model
              environment |> NonBlankText.text |> ExactText.value
              workingDirectory |> NonBlankText.text |> ExactText.value
              (SubagentLimits.maximumActive limits).ToString(CultureInfo.InvariantCulture)
              (SubagentLimits.maximumTools limits).ToString(CultureInfo.InvariantCulture)
              (SubagentLimits.maximumTurns limits).ToString(CultureInfo.InvariantCulture)
              (SubagentLimits.maximumActionsPerTurn limits).ToString(CultureInfo.InvariantCulture)
              (SubagentLimits.maximumDepth limits).ToString(CultureInfo.InvariantCulture)
              (SubagentLimits.maximumDurationMilliseconds limits).ToString(CultureInfo.InvariantCulture) ]

        let toolFields =
            publications
            |> List.collect (fun publication ->
                let contract = ToolPublication.contract publication

                [ publicationName publication
                  contract |> ToolContractKey.digest |> ContentDigest.toText ])

        let fields = baseFields @ toolFields

        let bytes = Canonical.fields fields |> Utf8.encode

        ContentDigest.compute bytes.LongLength bytes
        |> Result.defaultWith (fun failure ->
            invalidOp (sprintf "could not bind the subagent configuration: %A" failure))
        |> ContentDigest.toText

    let create
        limits
        model
        environment
        workingDirectory
        childPublications
        agent
        dispatcher
        clock
        attemptLimits
        resources
        reservation
        =
        let contentLimits = SubagentLimits.content limits

        let maximum =
            min contentLimits.maxInlineUtf8Bytes (ActionAttemptLimits.maximumResultBytes attemptLimits)

        if
            maximum < 512L
            || ActionAttemptLimits.maximumRunningHandleBytes attemptLimits < 128L
        then
            Error SubagentsFailure.ResultCapacityTooSmall
        else
            let credential =
                bindingCredential limits model environment workingDirectory childPublications

            let binding =
                ActionBinding.tryCreate "galatea-subagent" implementation authority credential
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "could not construct the subagent binding: %A" failure))

            let repeatability =
                Repeatability.tryDeduplicated "each command is keyed by its originating action identity"
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "could not construct subagent repeatability: %A" failure))

            let conflicts =
                ConflictScope.tryKnown 0 []
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "could not construct subagent conflict scope: %A" failure))

            let grant =
                { binding = binding
                  limits = attemptLimits
                  resources = resources
                  reservation = reservation
                  notificationRule = None
                  safety =
                    { effect = Some ActionEffectKind.Mutating
                      repeatability = Some repeatability
                      conflicts = Some conflicts
                      recovery = Some RecoveryRule.ReconcileOnly } }

            let schema =
                """{"oneOf":[{"type":"object","additionalProperties":false,"required":["operation","prompt"],"properties":{"operation":{"const":"start"},"prompt":{"type":"string"},"material":{"type":"array","items":{"type":"string"}},"tools":{"type":"array","items":{"type":"string"}},"maximum_turns":{"type":"integer","minimum":1},"maximum_actions_per_turn":{"type":"integer","minimum":0},"maximum_duration_ms":{"type":"integer","minimum":1}}},{"type":"object","additionalProperties":false,"required":["operation","handle","message"],"properties":{"operation":{"const":"steer"},"handle":{"type":"string"},"message":{"type":"string"}}},{"type":"object","additionalProperties":false,"required":["operation","handle"],"properties":{"operation":{"const":"cancel"},"handle":{"type":"string"}}}]}"""

            Ok
                { discovery =
                    { name = "subagent"
                      description =
                        "Start, steer, or cancel one bounded scratch context. It receives only explicit material and selected child tools, and reports through a stable handle."
                      inputSchema = schema
                      adapter =
                        adapter
                            limits
                            childPublications
                            model
                            environment
                            workingDirectory
                            agent
                            dispatcher
                            clock
                            maximum
                            contentLimits }
                  grant = grant
                  availability = ToolAvailability.Published }
