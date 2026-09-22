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
        | ShellTarget.DockerSandbox binding -> [ "docker-sandbox"; binding |> DockerSandbox.fingerprint ]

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
        MachineJson.parseObject "shell arguments" (ExactText.value input)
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

    let private resultContent (limits: ContentLimits) (store: Store) (snapshot: ShellSnapshot) =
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
                Ok(store.CaptureContent(limits, "application/octet-stream", output))
                |> Result.mapError (sprintf "shell output publication failed: %A")
                |> Result.bind (fun reference ->
                    ExactText.tryCreate limits.maxInlineUtf8Bytes (metadata snapshot "content_ref")
                    |> Result.mapError (sprintf "%A")
                    |> Result.bind (fun header ->
                        AgentContent.tryCreate limits [ ContentPart.Text header; ContentPart.Reference reference ]
                        |> Result.mapError (sprintf "%A")))

    let private workingDirectory localLimits authority (context: AttemptContext) requested =
        LocalFiles.resolve
            localLimits
            (ShellAuthority.local authority)
            context.binding.workingDirectory
            (Option.defaultValue "." requested)
        |> Result.mapError (fun failure -> sprintf "%A" failure.reason)
        |> Result.bind (fun path ->
            if Directory.Exists path then
                Ok path
            else
                Error "Shell working directory does not exist.")

    let private handler
        (localLimits: LocalFileLimits)
        (contentLimits: ContentLimits)
        (authority: ShellAuthority)
        (store: Store)
        (backend: ShellWorker.Backend)
        =
        let complete result =
            match result with
            | Error(ShellBackendFailure.Refused failure) ->
                CallOutcome.Refused(diagnostic contentLimits "refused" failure)
            | Error(ShellBackendFailure.Indeterminate failure) ->
                CallOutcome.Indeterminate(diagnostic contentLimits "indeterminate" failure)
            | Ok snapshot ->
                match resultContent contentLimits store snapshot with
                | Ok content -> CallOutcome.Returned(Some content)
                | Error failure -> CallOutcome.Indeterminate(diagnostic contentLimits "indeterminate" failure)

        let invoke context action input cancellation =
            task {
                let! result =
                    match input with
                    | Run(command, requested, wait, false) ->
                        match workingDirectory localLimits authority context requested with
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

        let recover context action input cancellation =
            task {
                let! result =
                    match input with
                    | Run(command, requested, wait, false) ->
                        let session = ShellWorker.deriveSession action

                        if backend.SessionExists session then
                            backend.SnapshotAsync(action, session, wait, cancellation)
                        else
                            match workingDirectory localLimits authority context requested with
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

        let declaration =
            BuiltinTools.declaration
                "shell"
                ("Run, interact with, or terminate a durable command session through "
                 + ShellAuthority.description authority
                 + ". Commands use pipes; terminal mode is unavailable. A running session remains addressable across turns and host restart.")
                """{"type":"object","properties":{"operation":{"type":"string","enum":["run","interact","terminate"]},"command":{"type":"string"},"cwd":{"type":"string"},"wait_ms":{"type":"integer","minimum":0,"maximum":60000},"terminal":{"type":"boolean"},"session":{"type":"string"},"input":{"type":"string"},"eof":{"type":"boolean"}},"required":["operation"],"additionalProperties":false}"""

        let validate (context: AttemptContext) input =
            let current =
                store.Session context.session
                |> Result.defaultWith invalidOp
                |> Option.defaultWith (fun () -> invalidOp "Session is unavailable.")

            let root = LocalAuthority.root (ShellAuthority.local authority)

            let fullScope (binding: SessionBinding) =
                binding.readScope |> List.exists (fun scope -> LocalFilePath.within scope root)
                && binding.writeScope |> List.exists (fun scope -> LocalFilePath.within scope root)

            if not (fullScope context.binding && fullScope current.binding) then
                Error
                    "The shell requires its entire sandbox workspace scope; it cannot enforce a narrower Session scope."
            else
                match input with
                | Run _ -> Ok()
                | Interact(session, _, _, _)
                | Terminate(session, _) ->
                    match backend.LaunchCall session with
                    | None -> Error "Shell session is unavailable."
                    | Some launch ->
                        match store.Call launch with
                        | Ok call when call.session = context.session -> Ok()
                        | _ -> Error "The shell session belongs to another Session."

        let dispatch recovering context call cancellation =
            task {
                match
                    parse call.arguments
                    |> Result.bind (fun input -> validate context input |> Result.map (fun () -> input))
                with
                | Error reason -> return CallOutcome.Refused(diagnostic contentLimits "refused" reason)
                | Ok input ->
                    if recovering then
                        return! recover context context.callId input cancellation
                    else
                        return! invoke context context.callId input cancellation
            }

        { declaration = declaration
          requiresWrite = true
          bind =
            ToolAdapter.binding
                (BuiltinTools.fingerprint (
                    [ declaration.contractKey
                      "root=" + LocalAuthority.root (ShellAuthority.local authority) ]
                    @ ShellAuthority.fingerprintMaterial authority
                    @ LocalAuthority.excluded (ShellAuthority.local authority)
                ))
                ReplayPolicy.AtMostOnce
                (fun callId call ->
                    parse call.arguments
                    |> Result.map (function
                        | Run _ -> ShellWorker.deriveSession callId
                        | Interact(session, _, _, _)
                        | Terminate(session, _) -> session)
                    |> Result.map (fun session -> Some("shell:" + session)))
          reconcile = Some(dispatch true)
          execute = dispatch false }

    let create
        (workerLimits: ShellWorkerLimits)
        (localLimits: LocalFileLimits)
        (contentLimits: ContentLimits)
        (authority: ShellAuthority)
        (store: Store)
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
            let root = Path.Combine(store.Directory, "shell-sessions")

            let backend =
                ShellWorker.Backend(
                    root,
                    (fun workingDirectory command -> ShellAuthority.plan workingDirectory command authority),
                    workerLimits,
                    store
                )

            Ok(handler localLimits contentLimits authority store backend)
