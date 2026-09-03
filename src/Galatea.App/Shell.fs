namespace Galatea.App

open System
open System.IO
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open Galatea.Core
open Galatea.Runtime

[<RequireQualifiedAccess>]
type ShellAuthorityFailure = | WorkspaceMismatch

[<RequireQualifiedAccess>]
type private ShellTarget =
    | Host of program: string * arguments: string list
    | DockerSandbox of DockerSandboxBinding

type ShellAuthority =
    private
        { targetValue: ShellTarget
          localValue: LocalAuthority }

module ShellAuthority =

    let internal createHostForTests program arguments local =
        { targetValue = ShellTarget.Host(program, arguments)
          localValue = local }

    let tryCreateDocker binding local =
        if
            not (String.Equals(DockerSandbox.workspace binding, LocalAuthority.root local, LocalFilePath.comparison))
        then
            Error ShellAuthorityFailure.WorkspaceMismatch
        else
            Ok
                { targetValue = ShellTarget.DockerSandbox binding
                  localValue = local }

    let local authority = authority.localValue

    let fingerprintMaterial authority =
        match authority.targetValue with
        | ShellTarget.Host(program, arguments) ->
            "host" :: program :: (arguments |> List.map (fun value -> "arg=" + value))
        | ShellTarget.DockerSandbox binding ->
            [ "docker-sandbox"
              binding
              |> DockerSandbox.fingerprint
              |> CapabilityFingerprint.digest
              |> ContentDigest.toText ]

    let internal plan workingDirectory command authority =
        match authority.targetValue with
        | ShellTarget.Host(program, arguments) ->
            Ok
                { program = program
                  arguments = arguments @ [ command ]
                  hostWorkingDirectory = workingDirectory
                  terminationIsConclusive = true }
        | ShellTarget.DockerSandbox binding ->
            DockerSandbox.validatePolicy binding
            |> Result.mapError (sprintf "%A")
            |> Result.map (fun () ->
                { program = DockerSandbox.cli binding
                  arguments = DockerSandbox.execArguments binding workingDirectory command
                  hostWorkingDirectory = DockerSandbox.workspace binding
                  terminationIsConclusive = false })

    let description authority =
        match authority.targetValue with
        | ShellTarget.Host _ -> "configured host process"
        | ShellTarget.DockerSandbox _ -> "Docker Sandbox"

[<RequireQualifiedAccess>]
type ShellFailure =
    | UnsupportedPlatform
    | InvalidContentLimits
    | InvalidObservationLimit

module Shell =

    type private Request =
        | Run of command: string * workingDirectory: string option * waitMilliseconds: int * terminal: bool
        | Interact of session: string * input: byte[] option * eof: bool * waitMilliseconds: int
        | Terminate of session: string * waitMilliseconds: int

    let private textContent (limits: ContentLimits) (value: string) =
        ExactText.tryCreate limits.maxInlineUtf8Bytes value
        |> Result.mapError (sprintf "%A")
        |> Result.bind (fun text ->
            AgentContent.tryCreate limits [ ContentPart.Text text ]
            |> Result.mapError (sprintf "%A"))

    let private boundedUtf8 (maximum: int64) (value: string) =
        let result = StringBuilder()
        let mutable used = 0L
        let mutable complete = false

        for rune in value.EnumerateRunes() do
            if not complete then
                let length = int64 rune.Utf8SequenceLength

                if used > maximum - length then
                    complete <- true
                else
                    result.Append(rune.ToString()) |> ignore
                    used <- used + length

        result.ToString()

    let private diagnostic (limits: ContentLimits) (status: string) (reason: string) =
        let root = JsonObject()
        root["status"] <- JsonValue.Create status
        root["transport"] <- JsonValue.Create "pipe"
        root["reason"] <- JsonValue.Create(boundedUtf8 384L reason)

        root.ToJsonString()
        |> textContent limits
        |> Result.defaultWith (fun _ ->
            textContent limits "{\"status\":\"unavailable\"}"
            |> Result.defaultWith (fun failure -> invalidOp ("invalid shell diagnostic: " + failure)))
        |> Problem.create

    let private unknown (accepted: Set<string>) (root: JsonElement) =
        root.EnumerateObject()
        |> Seq.tryFind (fun property -> not (Set.contains property.Name accepted))
        |> Option.map _.Name

    let private required (name: string) (root: JsonElement) =
        match root.TryGetProperty name with
        | true, value -> Ok value
        | false, _ -> Error(sprintf "field '%s' is required" name)

    let private stringValue name (value: JsonElement) =
        JsonValue.toResult (sprintf "field '%s' must be a string" name) value

    let private nonBlank name value =
        stringValue name value
        |> Result.bind (fun text ->
            if String.IsNullOrWhiteSpace text then
                Error(sprintf "field '%s' must not be blank" name)
            else
                Ok text)

    let private boolean name (value: JsonElement) =
        match value.ValueKind with
        | JsonValueKind.True -> Ok true
        | JsonValueKind.False -> Ok false
        | _ -> Error(sprintf "field '%s' must be a boolean" name)

    let private integer32 name (value: JsonElement) =
        let mutable parsed = 0

        if value.ValueKind = JsonValueKind.Number && value.TryGetInt32(&parsed) then
            Ok parsed
        else
            Error(sprintf "field '%s' must be a signed 32-bit integer" name)

    let private optional (name: string) parse (root: JsonElement) =
        match root.TryGetProperty name with
        | false, _ -> Ok None
        | true, value -> parse name value |> Result.map Some

    let private parseRun (root: JsonElement) =
        match unknown (set [ "operation"; "command"; "cwd"; "wait_ms"; "terminal" ]) root with
        | Some field -> Error(sprintf "shell run does not accept field '%s'" field)
        | None ->
            match
                required "command" root |> Result.bind (nonBlank "command"),
                optional "cwd" stringValue root,
                optional "wait_ms" integer32 root,
                optional "terminal" boolean root
            with
            | Ok command, Ok directory, Ok wait, Ok terminal ->
                Ok(Run(command, directory, Option.defaultValue 0 wait, Option.defaultValue false terminal))
            | Error failure, _, _, _
            | _, Error failure, _, _
            | _, _, Error failure, _
            | _, _, _, Error failure -> Error failure

    let private parseInteract (root: JsonElement) =
        match unknown (set [ "operation"; "session"; "input"; "eof"; "wait_ms" ]) root with
        | Some field -> Error(sprintf "shell interact does not accept field '%s'" field)
        | None ->
            match
                required "session" root |> Result.bind (nonBlank "session"),
                optional "input" stringValue root,
                optional "eof" boolean root,
                optional "wait_ms" integer32 root
            with
            | Ok session, Ok input, Ok eof, Ok wait when ShellWorkerStore.validSession session ->
                try
                    Ok(
                        Interact(
                            session,
                            input |> Option.map Utf8.encode,
                            Option.defaultValue false eof,
                            Option.defaultValue 0 wait
                        )
                    )
                with :? EncoderFallbackException ->
                    Error "field 'input' must be valid UTF-8"
            | Ok _, Ok _, Ok _, Ok _ -> Error "field 'session' is not a shell session identity"
            | Error failure, _, _, _
            | _, Error failure, _, _
            | _, _, Error failure, _
            | _, _, _, Error failure -> Error failure

    let private parseTerminate (root: JsonElement) =
        match unknown (set [ "operation"; "session"; "wait_ms" ]) root with
        | Some field -> Error(sprintf "shell terminate does not accept field '%s'" field)
        | None ->
            match required "session" root |> Result.bind (nonBlank "session"), optional "wait_ms" integer32 root with
            | Ok session, Ok wait when ShellWorkerStore.validSession session ->
                Ok(Terminate(session, Option.defaultValue 0 wait))
            | Ok _, Ok _ -> Error "field 'session' is not a shell session identity"
            | Error failure, _
            | _, Error failure -> Error failure

    let private parse input =
        ToolJson.singleText "shell" input
        |> Result.bind (MachineJson.parseObject "shell arguments")
        |> Result.bind (fun root ->
            match required "operation" root |> Result.bind (nonBlank "operation") with
            | Ok "run" -> parseRun root
            | Ok "interact" -> parseInteract root
            | Ok "terminate" -> parseTerminate root
            | Ok _ -> Error "field 'operation' must be run, interact, or terminate"
            | Error failure -> Error failure)

    let private commandState =
        function
        | ShellCommandState.Running -> "running"
        | ShellCommandState.Exited _ -> "exited"
        | ShellCommandState.Terminated _ -> "terminated"
        | ShellCommandState.Lost _ -> "lost"

    let private metadata (snapshot: ShellSnapshot) (delivery: string) =
        let root = JsonObject()
        let state = ShellSnapshot.commandState snapshot
        root["status"] <- JsonValue.Create "ok"
        root["transport"] <- JsonValue.Create "pipe"
        root["session"] <- JsonValue.Create(ShellSnapshot.session snapshot)
        root["command_state"] <- JsonValue.Create(commandState state)

        match state with
        | ShellCommandState.Exited code
        | ShellCommandState.Terminated(Some code) -> root["exit_code"] <- JsonValue.Create code
        | ShellCommandState.Lost reason -> root["state_reason"] <- JsonValue.Create(boundedUtf8 384L reason)
        | ShellCommandState.Running
        | ShellCommandState.Terminated None -> ()

        match ShellSnapshot.captureState snapshot with
        | ShellCaptureState.Complete -> root["capture_state"] <- JsonValue.Create "complete"
        | ShellCaptureState.Incomplete(offset, reason) ->
            root["capture_state"] <- JsonValue.Create "incomplete"
            root["first_missing_byte"] <- JsonValue.Create offset
            root["capture_reason"] <- JsonValue.Create(boundedUtf8 384L reason)

        root["input_closed"] <- JsonValue.Create(ShellSnapshot.inputClosed snapshot)
        root["output_start"] <- JsonValue.Create(ShellSnapshot.outputStart snapshot)
        root["output_end"] <- JsonValue.Create(ShellSnapshot.outputEnd snapshot)
        root["more_output"] <- JsonValue.Create(ShellSnapshot.moreOutput snapshot)
        root["ownership_complete"] <- JsonValue.Create(ShellSnapshot.ownershipComplete snapshot)
        root["output_delivery"] <- JsonValue.Create delivery
        root.ToJsonString()

    let private resultContent (limits: ContentLimits) clock store (snapshot: ShellSnapshot) =
        let output = ShellSnapshot.output snapshot

        if output.Length = 0 then
            metadata snapshot "none" |> textContent limits
        else
            let inlineResult =
                try
                    match
                        ExactText.tryCreate limits.maxInlineUtf8Bytes (metadata snapshot "inline_text"),
                        ExactText.tryCreate limits.maxInlineUtf8Bytes (Utf8.decode output)
                    with
                    | Ok header, Ok body ->
                        AgentContent.tryCreate limits [ ContentPart.Text header; ContentPart.Text body ]
                        |> Result.mapError (sprintf "%A")
                        |> Some
                    | _ -> None
                with :? DecoderFallbackException ->
                    None

            match inlineResult with
            | Some(Ok content) -> Ok content
            | _ ->
                AgentContentStore.publish limits.maxReferencedBytes (clock ()) store "application/octet-stream" output
                |> Result.mapError (sprintf "shell output publication failed: %A")
                |> Result.bind (fun reference ->
                    ExactText.tryCreate limits.maxInlineUtf8Bytes (metadata snapshot "content_ref")
                    |> Result.mapError (sprintf "%A")
                    |> Result.bind (fun header ->
                        AgentContent.tryCreate limits [ ContentPart.Text header; ContentPart.Reference reference ]
                        |> Result.mapError (sprintf "%A")))

    let private workingDirectory localLimits authority store operationId requested =
        AgentOperation.workingDirectory store operationId
        |> Result.map (NonBlankText.text >> ExactText.value)
        |> Result.mapError (sprintf "%A")
        |> Result.bind (fun recorded ->
            LocalFiles.resolve
                localLimits
                (ShellAuthority.local authority)
                recorded
                (Option.defaultValue "." requested)
            |> Result.mapError (fun failure -> sprintf "%A" failure.reason))
        |> Result.bind (fun resolved ->
            if Directory.Exists resolved then
                Ok resolved
            else
                Error "shell working directory does not exist")

    let private handler
        (localLimits: LocalFileLimits)
        (contentLimits: ContentLimits)
        (authority: ShellAuthority)
        clock
        (store: AgentStore)
        (backend: ShellWorker.Backend)
        =
        let complete result =
            match result with
            | Error(ShellBackendFailure.Refused failure) ->
                CallOutcome.Refused(diagnostic contentLimits "refused" failure)
            | Error(ShellBackendFailure.Indeterminate failure) ->
                CallOutcome.Indeterminate(diagnostic contentLimits "indeterminate" failure)
            | Ok snapshot ->
                match resultContent contentLimits clock store snapshot with
                | Ok content -> CallOutcome.Returned(Some content)
                | Error failure -> CallOutcome.Indeterminate(diagnostic contentLimits "indeterminate" failure)

        let invoke operationId action input cancellation =
            task {
                let! result =
                    match input with
                    | Run(command, requested, wait, false) ->
                        match workingDirectory localLimits authority store operationId requested with
                        | Ok directory -> backend.StartAsync(action, directory, command, wait, cancellation)
                        | Error failure ->
                            System.Threading.Tasks.Task.FromResult(Error(ShellBackendFailure.Refused failure))
                    | Interact(session, bytes, eof, wait) ->
                        backend.InteractAsync(action, session, bytes, eof, wait, cancellation)
                    | Terminate(session, wait) -> backend.TerminateAsync(action, session, wait, cancellation)
                    | Run(_, _, _, true) ->
                        System.Threading.Tasks.Task.FromResult(
                            Error(ShellBackendFailure.Refused "terminal mode is unavailable in the pipe adapter")
                        )

                return complete result
            }

        let recover operationId action input cancellation =
            task {
                let! result =
                    match input with
                    | Run(command, requested, wait, false) ->
                        let session = ShellWorker.deriveSession action

                        if backend.SessionExists session then
                            backend.SnapshotAsync(action, session, wait, cancellation)
                        else
                            match workingDirectory localLimits authority store operationId requested with
                            | Ok directory -> backend.StartAsync(action, directory, command, wait, cancellation)
                            | Error failure ->
                                System.Threading.Tasks.Task.FromResult(Error(ShellBackendFailure.Refused failure))
                    | Interact(session, bytes, eof, wait) ->
                        match backend.OperationState(session, action) with
                        | ShellOperationState.Applied -> backend.SnapshotAsync(action, session, wait, cancellation)
                        | ShellOperationState.Absent
                        | ShellOperationState.Queued ->
                            backend.InteractAsync(action, session, bytes, eof, wait, cancellation)
                        | ShellOperationState.Refused failure ->
                            System.Threading.Tasks.Task.FromResult(Error(ShellBackendFailure.Refused failure))
                        | ShellOperationState.Indeterminate failure ->
                            System.Threading.Tasks.Task.FromResult(Error(ShellBackendFailure.Indeterminate failure))
                        | ShellOperationState.SessionMissing ->
                            System.Threading.Tasks.Task.FromResult(
                                Error(ShellBackendFailure.Indeterminate "the shell session record is unavailable")
                            )
                    | Terminate(session, wait) ->
                        match backend.OperationState(session, action) with
                        | ShellOperationState.Absent
                        | ShellOperationState.Queued
                        | ShellOperationState.Applied -> backend.TerminateAsync(action, session, wait, cancellation)
                        | ShellOperationState.Refused failure ->
                            System.Threading.Tasks.Task.FromResult(Error(ShellBackendFailure.Refused failure))
                        | ShellOperationState.Indeterminate failure ->
                            System.Threading.Tasks.Task.FromResult(Error(ShellBackendFailure.Indeterminate failure))
                        | ShellOperationState.SessionMissing ->
                            System.Threading.Tasks.Task.FromResult(
                                Error(ShellBackendFailure.Indeterminate "the shell session record is unavailable")
                            )
                    | Run(_, _, _, true) ->
                        System.Threading.Tasks.Task.FromResult(
                            Error(ShellBackendFailure.Refused "terminal mode is unavailable in the pipe adapter")
                        )

                return complete result
            }

        let parsed operationId call =
            match call with
            | CapabilityCall.Tool request ->
                match OperationId.tryParse operationId, parse (ToolRequest.input request) with
                | Error _, _ ->
                    Error(
                        CallOutcome.Indeterminate(diagnostic contentLimits "indeterminate" "invalid operation identity")
                    )
                | _, Error failure -> Error(CallOutcome.Refused(diagnostic contentLimits "refused" failure))
                | Ok action, Ok input -> Ok(action, input)
            | _ -> Error(CallOutcome.Refused(diagnostic contentLimits "refused" "shell handles only tool calls"))

        let exclusionKey operationId call =
            let session =
                match call with
                | CapabilityCall.Tool request ->
                    parse (ToolRequest.input request)
                    |> Result.map (function
                        | Run _ -> ShellWorker.deriveSession operationId
                        | Interact(session, _, _, _)
                        | Terminate(session, _) -> session)
                | _ -> Error "shell handles only tool calls"

            session
            |> Result.mapError (fun failure -> diagnostic contentLimits "refused" failure)
            |> Result.map (fun value ->
                let text =
                    ExactText.tryCreate 128L ("shell:" + value)
                    |> Result.defaultWith (fun failure ->
                        invalidOp (sprintf "invalid shell exclusion text: %A" failure))

                text
                |> NonBlankText.tryCreate
                |> Result.map (ExclusionKey.create >> Some)
                |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid shell exclusion key: %A" failure)))

        { adapter = "local:shell"
          fingerprint =
            CapabilityFingerprint.derive (
                [ "local:shell"
                  "root=" + LocalAuthority.root (ShellAuthority.local authority) ]
                @ ShellAuthority.fingerprintMaterial authority
                @ (ShellAuthority.local authority
                   |> LocalAuthority.excluded
                   |> List.sortWith (fun left right -> StringComparer.Ordinal.Compare(left, right))
                   |> List.map (fun path -> "exclude=" + path))
            )
          replayPolicy = ReplayPolicy.AtMostOnce
          createsResultEvent = true
          exclusionKey = exclusionKey
          reconcile =
            Some(fun context call cancellation ->
                task {
                    let operationId = OperationId.toText context.operationId

                    match parsed operationId call with
                    | Error result -> return result
                    | Ok(action, input) ->
                        let! result = recover operationId action input cancellation
                        return result
                })
          execute =
            fun context call cancellation ->
                task {
                    let operationId = OperationId.toText context.operationId

                    match parsed operationId call with
                    | Error result -> return result
                    | Ok(action, input) -> return! invoke operationId action input cancellation
                } }

    let create
        (workerLimits: ShellWorkerLimits)
        (localLimits: LocalFileLimits)
        (contentLimits: ContentLimits)
        (authority: ShellAuthority)
        clock
        (store: AgentStore)
        =
        if
            not (OperatingSystem.IsLinux() || OperatingSystem.IsAndroid())
            || not (File.Exists "/usr/bin/setsid")
        then
            Error ShellFailure.UnsupportedPlatform
        elif contentLimits.maxParts < 2 || contentLimits.maxInlineUtf8Bytes < 1024L then
            Error ShellFailure.InvalidContentLimits
        elif int64 (ShellWorkerLimits.maximumObservationBytes workerLimits) > contentLimits.maxReferencedBytes then
            Error ShellFailure.InvalidObservationLimit
        else
            let root =
                let databaseDirectory =
                    AgentStore.databasePath store
                    |> Path.GetDirectoryName
                    |> Option.ofObj
                    |> Option.defaultWith (fun () -> invalidOp "agent store path has no parent directory")

                Path.Combine(databaseDirectory, "shell-sessions")

            let backend =
                ShellWorker.Backend(
                    root,
                    (fun workingDirectory command -> ShellAuthority.plan workingDirectory command authority),
                    workerLimits,
                    store
                )

            Ok
                { name = "shell"
                  description =
                    "Run, interact with, or terminate a durable command session through "
                    + ShellAuthority.description authority
                    + ". Input is exact UTF-8; terminal mode is unavailable."
                  inputSchema =
                    """{"oneOf":[{"type":"object","additionalProperties":false,"required":["operation","command"],"properties":{"operation":{"const":"run"},"command":{"type":"string","minLength":1},"cwd":{"type":"string"},"wait_ms":{"type":"integer","minimum":0},"terminal":{"type":"boolean"}}},{"type":"object","additionalProperties":false,"required":["operation","session"],"properties":{"operation":{"const":"interact"},"session":{"type":"string","minLength":1},"input":{"type":"string"},"eof":{"type":"boolean"},"wait_ms":{"type":"integer","minimum":0}}},{"type":"object","additionalProperties":false,"required":["operation","session"],"properties":{"operation":{"const":"terminate"},"session":{"type":"string","minLength":1},"wait_ms":{"type":"integer","minimum":0}}}]}"""
                  handler = handler localLimits contentLimits authority clock store backend }
