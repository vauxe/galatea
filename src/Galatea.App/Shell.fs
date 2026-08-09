namespace Galatea.App

open System
open System.Globalization
open System.IO
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

[<RequireQualifiedAccess>]
type ShellAuthorityFailure =
    | InvalidProgram
    | InvalidArguments

type ShellAuthority =
    private
        { programValue: string
          argumentValues: string list
          localValue: LocalAuthority }

module ShellAuthority =

    let private boundedText (maximum: int64) (value: string) =
        if isNull value then
            false
        else
            try
                int64 (Utf8.byteCount value) <= maximum
            with :? EncoderFallbackException ->
                false

    let tryCreate (program: string) (arguments: string list) (localAuthority: LocalAuthority) =
        if String.IsNullOrWhiteSpace program then
            Error ShellAuthorityFailure.InvalidProgram
        elif arguments.Length > 64 || arguments |> List.exists (boundedText 4096L >> not) then
            Error ShellAuthorityFailure.InvalidArguments
        else
            try
                let normalized = Path.GetFullPath program

                if not (File.Exists normalized) || not (boundedText 4096L normalized) then
                    Error ShellAuthorityFailure.InvalidProgram
                else
                    Ok
                        { programValue = normalized
                          argumentValues = arguments
                          localValue = localAuthority }
            with
            | :? ArgumentException
            | :? NotSupportedException
            | :? PathTooLongException -> Error ShellAuthorityFailure.InvalidProgram

    let program authority = authority.programValue
    let arguments authority = authority.argumentValues
    let local authority = authority.localValue

[<RequireQualifiedAccess>]
type ShellFailure =
    | UnsupportedPlatform
    | ResultCapacityTooSmall
    | ObservationCapacityTooLarge
    | RunningHandleCapacityTooSmall
    | ContentShapeTooSmall

module Shell =

    [<Literal>]
    let authority = "galatea.shell.unconfined"

    [<Literal>]
    let private resultMetadataReserve = 2048L

    type private Request =
        | Run of command: string * workingDirectory: string option * waitMilliseconds: int * terminal: bool
        | Interact of session: string * input: byte[] option * eof: bool * waitMilliseconds: int
        | Terminate of session: string * waitMilliseconds: int

    let private implementation =
        ContentDigest.compute 256L (Utf8.encode "galatea-shell-durable-pipe-v1")
        |> Result.defaultWith (fun failure -> invalidOp (sprintf "could not identify shell implementation: %A" failure))

    let private singleText = ToolJson.singleText "shell"
    let private unknownField = ToolJson.unknownField
    let private required = ToolJson.required "shell"
    let private stringValue = ToolJson.stringValue ""
    let private nonBlankString = ToolJson.nonBlankString ""
    let private boolean = ToolJson.boolean ""
    let private integer32 = ToolJson.strictInteger32 ""
    let private optional = ToolJson.optional

    let private parseRun root =
        let allowed = Set.ofList [ "operation"; "command"; "cwd"; "wait_ms"; "terminal" ]

        match unknownField allowed root with
        | Some field -> Error(sprintf "shell run does not accept field '%s'" field)
        | None ->
            match
                required "command" root |> Result.bind (nonBlankString "command"),
                optional "cwd" stringValue root,
                optional "wait_ms" integer32 root,
                optional "terminal" boolean root
            with
            | Ok command, Ok workingDirectory, Ok waitMilliseconds, Ok terminal ->
                Ok(
                    Run(
                        command,
                        workingDirectory,
                        waitMilliseconds |> Option.defaultValue 0,
                        terminal |> Option.defaultValue false
                    )
                )
            | Error failure, _, _, _
            | _, Error failure, _, _
            | _, _, Error failure, _
            | _, _, _, Error failure -> Error failure

    let private parseInteract root =
        let allowed = Set.ofList [ "operation"; "session"; "input"; "eof"; "wait_ms" ]

        match unknownField allowed root with
        | Some field -> Error(sprintf "shell interact does not accept field '%s'" field)
        | None ->
            match
                required "session" root |> Result.bind (nonBlankString "session"),
                optional "input" stringValue root,
                optional "eof" boolean root,
                optional "wait_ms" integer32 root
            with
            | Ok session, Ok input, Ok eof, Ok waitMilliseconds ->
                Ok(
                    Interact(
                        session,
                        input |> Option.map Utf8.encode,
                        eof |> Option.defaultValue false,
                        waitMilliseconds |> Option.defaultValue 0
                    )
                )
            | Error failure, _, _, _
            | _, Error failure, _, _
            | _, _, Error failure, _
            | _, _, _, Error failure -> Error failure

    let private parseTerminate root =
        let allowed = Set.ofList [ "operation"; "session"; "wait_ms" ]

        match unknownField allowed root with
        | Some field -> Error(sprintf "shell terminate does not accept field '%s'" field)
        | None ->
            match
                required "session" root |> Result.bind (nonBlankString "session"), optional "wait_ms" integer32 root
            with
            | Ok session, Ok waitMilliseconds -> Ok(Terminate(session, waitMilliseconds |> Option.defaultValue 0))
            | Error failure, _
            | _, Error failure -> Error failure

    let private parse input =
        singleText input
        |> Result.bind (MachineJson.parseObject "shell arguments")
        |> Result.bind (fun root ->
            match required "operation" root |> Result.bind (nonBlankString "operation") with
            | Ok "run" -> parseRun root
            | Ok "interact" -> parseInteract root
            | Ok "terminate" -> parseTerminate root
            | Ok _ -> Error "shell field 'operation' must be 'run', 'interact', or 'terminate'"
            | Error failure -> Error failure)

    let private addString (target: JsonObject) (name: string) (value: string) = target[name] <- JsonValue.Create value

    let private addInt64 (target: JsonObject) (name: string) (value: int64) = target[name] <- JsonValue.Create value

    let private addBool (target: JsonObject) (name: string) (value: bool) = target[name] <- JsonValue.Create value

    let private boundedUtf8 maximum (value: string) =
        let validLength =
            try
                Some(int64 (Utf8.byteCount value))
            with :? EncoderFallbackException ->
                None

        match validLength with
        | Some length when length <= maximum -> value
        | None -> "invalid diagnostic text"
        | Some _ ->
            let result = StringBuilder()
            let mutable used = 0L
            let mutable full = false

            for rune in value.EnumerateRunes() do
                if not full then
                    let scalar = rune.ToString()
                    let bytes = int64 rune.Utf8SequenceLength

                    if used > maximum - bytes then
                        full <- true
                    else
                        result.Append scalar |> ignore
                        used <- used + bytes

            result.ToString()

    let private contentSize = ToolResult.size

    let private textContent = ToolResult.tryText

    let private diagnostic contentLimits maximum status reason =
        let root = JsonObject()
        addString root "status" status
        addString root "mode" "unconfined"
        addString root "transport" "pipe"
        addString root "reason" (boundedUtf8 384L reason)

        root.ToJsonString()
        |> textContent contentLimits maximum
        |> Option.orElseWith (fun () -> textContent contentLimits maximum "{\"status\":\"unavailable\"}")
        |> Option.defaultWith (fun () -> invalidOp "validated shell result capacity became unusable")

    let private stateName =
        function
        | ShellCommandState.Running -> "running"
        | ShellCommandState.Exited _ -> "exited"
        | ShellCommandState.Terminated _ -> "terminated"
        | ShellCommandState.Lost _ -> "lost"

    let private stateMetadata snapshot delivery =
        let root = JsonObject()
        addString root "status" "ok"
        addString root "mode" "unconfined"
        addString root "transport" "pipe"
        addString root "session" (ShellSnapshot.session snapshot)
        let commandState = ShellSnapshot.commandState snapshot
        addString root "command_state" (stateName commandState)

        match commandState with
        | ShellCommandState.Exited exitCode -> addInt64 root "exit_code" (int64 exitCode)
        | ShellCommandState.Terminated(Some exitCode) -> addInt64 root "exit_code" (int64 exitCode)
        | ShellCommandState.Lost reason -> addString root "state_reason" (boundedUtf8 384L reason)
        | ShellCommandState.Running
        | ShellCommandState.Terminated None -> ()

        match ShellSnapshot.captureState snapshot with
        | ShellCaptureState.Complete -> addString root "capture_state" "complete"
        | ShellCaptureState.Incomplete(firstMissingByte, reason) ->
            addString root "capture_state" "incomplete"
            addInt64 root "first_missing_byte" firstMissingByte
            addString root "capture_reason" (boundedUtf8 384L reason)

        addBool root "input_closed" (ShellSnapshot.inputClosed snapshot)
        addInt64 root "output_start" (ShellSnapshot.outputStart snapshot)
        addInt64 root "output_end" (ShellSnapshot.outputEnd snapshot)
        addBool root "more_output" (ShellSnapshot.moreOutput snapshot)
        addBool root "ownership_complete" (ShellSnapshot.ownershipComplete snapshot)
        addString root "output_delivery" delivery
        root.ToJsonString()

    let private resultContent contentLimits maximum agent snapshot =
        let output = ShellSnapshot.output snapshot

        if output.Length = 0 then
            match stateMetadata snapshot "none" |> textContent contentLimits maximum with
            | Some content -> Ok content
            | None -> Error "shell result metadata exceeds retained-result capacity"
        else
            let inlineResult =
                try
                    let body = Utf8.decode output

                    match
                        ExactText.tryCreate contentLimits.maxInlineUtf8Bytes (stateMetadata snapshot "inline_text"),
                        ExactText.tryCreate contentLimits.maxInlineUtf8Bytes body
                    with
                    | Ok metadata, Ok text ->
                        StateContent.tryCreate contentLimits [ AgentContent.Text metadata; AgentContent.Text text ]
                        |> Result.toOption
                        |> Option.filter (fun content -> contentSize content <= maximum)
                    | _ -> None
                with :? DecoderFallbackException ->
                    None

            match inlineResult with
            | Some content -> Ok content
            | None ->
                let metadata = stateMetadata snapshot "content_ref"

                match ExactText.tryCreate contentLimits.maxInlineUtf8Bytes metadata with
                | Error _ -> Error "shell result metadata exceeds retained-result capacity"
                | Ok metadataText when output.LongLength > contentLimits.maxReferencedBytes ->
                    Error "shell output exceeds referenced-content capacity"
                | Ok metadataText when ExactText.utf8ByteLength metadataText > maximum - output.LongLength ->
                    Error "shell output exceeds retained-result capacity"
                | Ok metadataText ->
                    match
                        Content.publish
                            contentLimits.maxReferencedBytes
                            (Agent.store agent)
                            "application/octet-stream"
                            output
                    with
                    | Error failure -> Error(sprintf "shell output publication failed: %A" failure.reason)
                    | Ok reference ->
                        StateContent.tryCreate
                            contentLimits
                            [ AgentContent.Text metadataText; AgentContent.Reference reference ]
                        |> Result.mapError (sprintf "shell result is invalid: %A")
                        |> Result.bind (fun content ->
                            if contentSize content <= maximum then
                                Ok content
                            else
                                Error "shell output exceeds retained-result capacity")

    let private runningHandle contentLimits maximum session =
        let root = JsonObject()
        addString root "session" session
        addString root "backend" "durable_pipe_v1"

        root.ToJsonString()
        |> textContent contentLimits maximum
        |> Option.defaultWith (fun () -> invalidOp "validated shell running-handle capacity became unusable")

    let private terminalAndOwned snapshot =
        ShellSnapshot.ownershipComplete snapshot
        && match ShellSnapshot.commandState snapshot with
           | ShellCommandState.Exited _
           | ShellCommandState.Terminated _ -> true
           | ShellCommandState.Running
           | ShellCommandState.Lost _ -> false

    let private workingDirectory localLimits shellAuthority agent attempt requested =
        Operations.openWorkingDirectory agent (ActionAttempt.action attempt)
        |> Result.mapError (fun failure -> sprintf "%A" failure.reason)
        |> Result.bind (fun recorded ->
            LocalFiles.resolve
                localLimits
                (ShellAuthority.local shellAuthority)
                (recorded |> NonBlankText.text |> ExactText.value)
                (requested |> Option.defaultValue ".")
            |> Result.mapError (fun failure -> sprintf "%A" failure.reason))
        |> Result.bind (fun resolved ->
            if Directory.Exists resolved then
                Ok resolved
            else
                Error "shell working directory does not exist")

    let private invokeSnapshot contentLimits maximum handleMaximum agent operation snapshot =
        match resultContent contentLimits maximum agent snapshot with
        | Error failure ->
            ToolInvocation.Uncertain(diagnostic contentLimits maximum "uncertain" failure, Some ResourceUsage.zero)
        | Ok result ->
            match operation with
            | "run" when not (terminalAndOwned snapshot) ->
                ToolInvocation.ReturnedOpen(
                    result,
                    Some(runningHandle contentLimits handleMaximum (ShellSnapshot.session snapshot)),
                    Some ResourceUsage.zero
                )
            | "terminate" when not (terminalAndOwned snapshot) ->
                ToolInvocation.ReturnedOpen(
                    result,
                    Some(runningHandle contentLimits handleMaximum (ShellSnapshot.session snapshot)),
                    Some ResourceUsage.zero
                )
            | _ -> ToolInvocation.Completed(result, Some ResourceUsage.zero)

    let private backendFailure contentLimits maximum =
        function
        | ShellBackendFailure.Refused reason ->
            ToolInvocation.Refused(diagnostic contentLimits maximum "refused" reason, Some ResourceUsage.zero)
        | ShellBackendFailure.Uncertain reason ->
            ToolInvocation.Uncertain(diagnostic contentLimits maximum "uncertain" reason, Some ResourceUsage.zero)

    let private inspectionEvidence contentLimits maximum session commandState captureState ownershipComplete =
        let root = JsonObject()
        addString root "status" "reconciled"
        addString root "mode" "unconfined"
        addString root "transport" "pipe"
        addString root "session" session
        addString root "command_state" (stateName commandState)
        addBool root "ownership_complete" ownershipComplete

        match captureState with
        | ShellCaptureState.Complete -> addString root "capture_state" "complete"
        | ShellCaptureState.Incomplete(firstMissingByte, reason) ->
            addString root "capture_state" "incomplete"
            addInt64 root "first_missing_byte" firstMissingByte
            addString root "capture_reason" (boundedUtf8 384L reason)

        root.ToJsonString()
        |> textContent contentLimits maximum
        |> Option.defaultWith (fun () ->
            diagnostic contentLimits maximum "reconciled" "shell state metadata unavailable")

    let private classifySession contentLimits maximum (backend: ShellWorker.Backend) session =
        match backend.Inspect session with
        | Error failure ->
            let reason =
                match failure with
                | ShellBackendFailure.Refused value
                | ShellBackendFailure.Uncertain value -> value

            ToolReconciliation.StillUnknown(
                Some(diagnostic contentLimits maximum "recovery_unknown" reason),
                Some ResourceUsage.zero
            )
        | Ok(commandState, captureState, ownershipComplete) ->
            let evidence =
                inspectionEvidence contentLimits maximum session commandState captureState ownershipComplete

            match commandState, ownershipComplete with
            | ShellCommandState.Exited _, true
            | ShellCommandState.Terminated _, true ->
                ToolReconciliation.ProvenStopped(evidence, Some ResourceUsage.zero)
            | ShellCommandState.Running, _ -> ToolReconciliation.StillRunning(Some evidence, Some ResourceUsage.zero)
            | ShellCommandState.Lost _, _
            | ShellCommandState.Exited _, false
            | ShellCommandState.Terminated _, false ->
                ToolReconciliation.StillUnknown(Some evidence, Some ResourceUsage.zero)

    let private settleLaunch contentLimits maximum clock agent (backend: ShellWorker.Backend) session snapshot =
        if terminalAndOwned snapshot then
            let launchAction =
                backend.LaunchAction session
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "could not identify the shell launch action: %A" failure))

            let state =
                Operations.openState contentLimits agent launchAction
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "could not open the shell launch action: %A" failure))

            if ActionState.settlement state = Some EffectSettlement.MayStillRun then
                let attempt =
                    state
                    |> ActionState.latestAttempt
                    |> Option.defaultWith (fun () -> invalidOp "the open shell launch has no attempt")

                let evidence =
                    inspectionEvidence
                        contentLimits
                        maximum
                        session
                        (ShellSnapshot.commandState snapshot)
                        (ShellSnapshot.captureState snapshot)
                        (ShellSnapshot.ownershipComplete snapshot)

                Operations.recordProvenStopped contentLimits agent attempt evidence (clock ())
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "could not settle the shell launch action: %A" failure))
                |> ignore

    let private adapter
        contentLimits
        maximum
        handleMaximum
        localLimits
        shellAuthority
        clock
        agent
        (backend: ShellWorker.Backend)
        =
        let prepare input =
            match parse input with
            | Error failure -> Error(diagnostic contentLimits maximum "refused" failure)
            | Ok(Run(_, _, _, true)) ->
                Error(diagnostic contentLimits maximum "refused" "terminal mode is unavailable in the pipe adapter")
            | Ok request ->
                Ok(fun invocation cancellation ->
                    task {
                        let attempt = ToolInvocationRequest.attempt invocation
                        let actionId = ActionAttempt.action attempt

                        let! outcome =
                            match request with
                            | Run(command, requestedDirectory, waitMilliseconds, false) ->
                                match workingDirectory localLimits shellAuthority agent attempt requestedDirectory with
                                | Error failure -> Task.FromResult(Error(ShellBackendFailure.Refused failure))
                                | Ok directory ->
                                    backend.StartAsync(actionId, directory, command, waitMilliseconds, cancellation)
                            | Interact(session, inputBytes, eof, waitMilliseconds) ->
                                backend.InteractAsync(
                                    actionId,
                                    session,
                                    inputBytes,
                                    eof,
                                    waitMilliseconds,
                                    cancellation
                                )
                            | Terminate(session, waitMilliseconds) ->
                                backend.TerminateAsync(actionId, session, waitMilliseconds, cancellation)
                            | Run(_, _, _, true) -> invalidOp "terminal launch passed shell preparation"

                        return
                            match outcome with
                            | Error failure -> backendFailure contentLimits maximum failure
                            | Ok snapshot ->
                                match request with
                                | Interact(session, _, _, _)
                                | Terminate(session, _) ->
                                    settleLaunch contentLimits maximum clock agent backend session snapshot
                                | Run _ -> ()

                                invokeSnapshot
                                    contentLimits
                                    maximum
                                    handleMaximum
                                    agent
                                    (match request with
                                     | Run _ -> "run"
                                     | Interact _ -> "interact"
                                     | Terminate _ -> "terminate")
                                    snapshot
                    })

        let reconcile recovery (_: CancellationToken) =
            task {
                let attempt = ToolRecoveryRequest.attempt recovery
                let actionId = ActionAttempt.action attempt

                return
                    match parse (ActionAttempt.request attempt) with
                    | Error failure ->
                        ToolReconciliation.StillUnknown(
                            Some(diagnostic contentLimits maximum "recovery_unknown" failure),
                            Some ResourceUsage.zero
                        )
                    | Ok(Run _) ->
                        let session = ShellWorker.deriveSession actionId

                        if backend.SessionExists session then
                            classifySession contentLimits maximum backend session
                        else
                            ToolReconciliation.StillUnknown(
                                Some(
                                    diagnostic
                                        contentLimits
                                        maximum
                                        "recovery_unknown"
                                        "the stable shell session record is unavailable"
                                ),
                                Some ResourceUsage.zero
                            )
                    | Ok(Interact(session, input, eof, _)) when input.IsNone && not eof ->
                        ToolReconciliation.ProvenStopped(
                            diagnostic contentLimits maximum "reconciled" "the shell poll has no external effect",
                            Some ResourceUsage.zero
                        )
                    | Ok(Interact(session, _, _, _)) ->
                        match backend.OperationState(session, actionId) with
                        | ShellOperationState.Absent
                        | ShellOperationState.Refused _
                        | ShellOperationState.Applied ->
                            ToolReconciliation.ProvenStopped(
                                diagnostic
                                    contentLimits
                                    maximum
                                    "reconciled"
                                    "the shell input operation is no longer active",
                                Some ResourceUsage.zero
                            )
                        | ShellOperationState.SessionMissing ->
                            ToolReconciliation.StillUnknown(
                                Some(
                                    diagnostic
                                        contentLimits
                                        maximum
                                        "recovery_unknown"
                                        "the shell session record is unavailable"
                                ),
                                Some ResourceUsage.zero
                            )
                        | ShellOperationState.Queued -> classifySession contentLimits maximum backend session
                        | ShellOperationState.Uncertain reason ->
                            ToolReconciliation.StillUnknown(
                                Some(diagnostic contentLimits maximum "recovery_unknown" reason),
                                Some ResourceUsage.zero
                            )
                    | Ok(Terminate(session, _)) ->
                        match backend.OperationState(session, actionId) with
                        | ShellOperationState.Absent
                        | ShellOperationState.Refused _ ->
                            ToolReconciliation.ProvenStopped(
                                diagnostic
                                    contentLimits
                                    maximum
                                    "reconciled"
                                    "the shell termination request was not active",
                                Some ResourceUsage.zero
                            )
                        | ShellOperationState.SessionMissing ->
                            ToolReconciliation.StillUnknown(
                                Some(
                                    diagnostic
                                        contentLimits
                                        maximum
                                        "recovery_unknown"
                                        "the shell session record is unavailable"
                                ),
                                Some ResourceUsage.zero
                            )
                        | ShellOperationState.Queued
                        | ShellOperationState.Applied -> classifySession contentLimits maximum backend session
                        | ShellOperationState.Uncertain reason ->
                            ToolReconciliation.StillUnknown(
                                Some(diagnostic contentLimits maximum "recovery_unknown" reason),
                                Some ResourceUsage.zero
                            )
            }

        let independentControl =
            ConflictScope.tryKnown 0 []
            |> Result.defaultWith (fun failure ->
                invalidOp (sprintf "could not construct shell control conflicts: %A" failure))

        let requestConflicts input =
            match parse input with
            | Ok(Interact _)
            | Ok(Terminate _) -> independentControl
            | Ok(Run _)
            | Error _ -> ConflictScope.broad

        ToolAdapter.createWithRequestConflicts implementation requestConflicts prepare reconcile

    let private binding credential =
        ActionBinding.tryCreate "galatea-shell-durable-pipe" implementation authority credential
        |> Result.defaultWith (fun failure -> invalidOp (sprintf "could not construct shell binding: %A" failure))

    let private credential shellAuthority =
        let arguments = ShellAuthority.arguments shellAuthority

        let exclusions =
            ShellAuthority.local shellAuthority |> LocalAuthority.excluded |> List.sort

        Canonical.fields (
            [ "galatea-shell-authority-v1"
              "program"
              ShellAuthority.program shellAuthority
              "arguments"
              arguments.Length.ToString(CultureInfo.InvariantCulture) ]
            @ arguments
            @ [ "root"
                LocalAuthority.root (ShellAuthority.local shellAuthority)
                "excluded"
                exclusions.Length.ToString(CultureInfo.InvariantCulture) ]
            @ exclusions
        )
        |> Utf8.encode
        |> ContentDigest.compute Int64.MaxValue
        |> Result.defaultWith (fun failure -> invalidOp (sprintf "shell authority digest failed: %A" failure))
        |> ContentDigest.toText
        |> fun digest -> "boundary:" + digest

    let create workerLimits stateLimits localLimits shellAuthority clock agent attemptLimits resources reservation =
        let contentLimits = StateLimits.content stateLimits

        let maximum =
            min contentLimits.maxInlineUtf8Bytes (ActionAttemptLimits.maximumResultBytes attemptLimits)

        let handleMaximum = ActionAttemptLimits.maximumRunningHandleBytes attemptLimits

        if
            not (OperatingSystem.IsLinux() || OperatingSystem.IsAndroid())
            || not (File.Exists "/usr/bin/setsid")
        then
            Error ShellFailure.UnsupportedPlatform
        elif maximum <= resultMetadataReserve then
            Error ShellFailure.ResultCapacityTooSmall
        elif int64 (ShellWorkerLimits.maximumObservationBytes workerLimits) > maximum - resultMetadataReserve then
            Error ShellFailure.ObservationCapacityTooLarge
        elif handleMaximum < 160L then
            Error ShellFailure.RunningHandleCapacityTooSmall
        elif contentLimits.maxParts < 2 then
            Error ShellFailure.ContentShapeTooSmall
        else
            let backend =
                ShellWorker.Backend(
                    Path.Combine(Store.directoryPath (Agent.store agent), "shell-sessions"),
                    ShellAuthority.program shellAuthority,
                    ShellAuthority.arguments shellAuthority,
                    workerLimits,
                    contentLimits,
                    agent
                )

            let shellAdapter =
                adapter contentLimits maximum handleMaximum localLimits shellAuthority clock agent backend

            let shellSchema =
                """{"oneOf":[{"type":"object","additionalProperties":false,"required":["operation","command"],"properties":{"operation":{"const":"run"},"command":{"type":"string","minLength":1},"cwd":{"type":"string"},"wait_ms":{"type":"integer","minimum":0},"terminal":{"type":"boolean"}}},{"type":"object","additionalProperties":false,"required":["operation","session"],"properties":{"operation":{"const":"interact"},"session":{"type":"string","minLength":1},"input":{"type":"string"},"eof":{"type":"boolean"},"wait_ms":{"type":"integer","minimum":0}}},{"type":"object","additionalProperties":false,"required":["operation","session"],"properties":{"operation":{"const":"terminate"},"session":{"type":"string","minLength":1},"wait_ms":{"type":"integer","minimum":0}}}]}"""

            Ok
                { discovery =
                    { name = "shell"
                      description =
                        "Run, interact with, or terminate a durable command session through the UNCONFINED pipe adapter. Input is exact UTF-8; terminal mode is unavailable."
                      inputSchema = shellSchema
                      adapter = shellAdapter }
                  grant =
                    { binding = binding (credential shellAuthority)
                      limits = attemptLimits
                      resources = resources
                      reservation = reservation
                      notificationRule = None
                      safety =
                        { effect = Some ActionEffectKind.Mutating
                          repeatability = Some Repeatability.unsafeToRepeat
                          conflicts = Some ConflictScope.broad
                          recovery = Some RecoveryRule.ReconcileOnly } }
                  availability = ToolAvailability.Published }
