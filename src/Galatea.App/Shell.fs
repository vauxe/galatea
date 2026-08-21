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
type ShellAuthorityFailure =
    | InvalidProgram
    | InvalidArguments

type ShellAuthority =
    private
        { programValue: string
          argumentValues: string list
          localValue: LocalAuthority }

module ShellAuthority =

    let tryCreate (program: string) (arguments: string list) (local: LocalAuthority) =
        if String.IsNullOrWhiteSpace program then
            Error ShellAuthorityFailure.InvalidProgram
        elif
            arguments.Length > 64
            || (arguments
                |> List.exists (fun value ->
                    isNull value
                    || (try
                            int64 (Utf8.byteCount value) > 4096L
                        with :? EncoderFallbackException ->
                            true)))
        then
            Error ShellAuthorityFailure.InvalidArguments
        else
            try
                let normalized = Path.GetFullPath program

                if not (File.Exists normalized) || int64 (Utf8.byteCount normalized) > 4096L then
                    Error ShellAuthorityFailure.InvalidProgram
                else
                    Ok
                        { programValue = normalized
                          argumentValues = arguments
                          localValue = local }
            with
            | :? ArgumentException
            | :? NotSupportedException
            | :? PathTooLongException
            | :? EncoderFallbackException -> Error ShellAuthorityFailure.InvalidProgram

    let program authority = authority.programValue
    let arguments authority = authority.argumentValues
    let local authority = authority.localValue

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
            StateContent.tryCreate limits [ AgentContent.Text text ]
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
        root["mode"] <- JsonValue.Create "unconfined"
        root["transport"] <- JsonValue.Create "pipe"
        root["reason"] <- JsonValue.Create(boundedUtf8 384L reason)

        root.ToJsonString()
        |> textContent limits
        |> Result.defaultWith (fun _ ->
            textContent limits "{\"status\":\"unavailable\"}"
            |> Result.defaultWith (fun failure -> invalidOp ("invalid shell diagnostic: " + failure)))

    let private unknown (accepted: Set<string>) (root: JsonElement) =
        root.EnumerateObject()
        |> Seq.tryFind (fun property -> not (Set.contains property.Name accepted))
        |> Option.map _.Name

    let private required (name: string) (root: JsonElement) =
        match root.TryGetProperty name with
        | true, value -> Ok value
        | false, _ -> Error(sprintf "field '%s' is required" name)

    let private stringValue name (value: JsonElement) =
        if value.ValueKind = JsonValueKind.String && not (isNull (value.GetString())) then
            Ok(value.GetString())
        else
            Error(sprintf "field '%s' must be a string" name)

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
            | Ok session, Ok input, Ok eof, Ok wait ->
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
            | Error failure, _, _, _
            | _, Error failure, _, _
            | _, _, Error failure, _
            | _, _, _, Error failure -> Error failure

    let private parseTerminate (root: JsonElement) =
        match unknown (set [ "operation"; "session"; "wait_ms" ]) root with
        | Some field -> Error(sprintf "shell terminate does not accept field '%s'" field)
        | None ->
            match required "session" root |> Result.bind (nonBlank "session"), optional "wait_ms" integer32 root with
            | Ok session, Ok wait -> Ok(Terminate(session, Option.defaultValue 0 wait))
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
        root["mode"] <- JsonValue.Create "unconfined"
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
                        StateContent.tryCreate limits [ AgentContent.Text header; AgentContent.Text body ]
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
                        StateContent.tryCreate limits [ AgentContent.Text header; AgentContent.Reference reference ]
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
                EffectResult.Refused(diagnostic contentLimits "refused" failure)
            | Error(ShellBackendFailure.Uncertain failure) ->
                EffectResult.Unknown(diagnostic contentLimits "uncertain" failure)
            | Ok snapshot ->
                match resultContent contentLimits clock store snapshot with
                | Ok content -> EffectResult.Returned(Some content)
                | Error failure -> EffectResult.Unknown(diagnostic contentLimits "uncertain" failure)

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
                        | ShellOperationState.Uncertain failure ->
                            System.Threading.Tasks.Task.FromResult(Error(ShellBackendFailure.Uncertain failure))
                        | ShellOperationState.SessionMissing ->
                            System.Threading.Tasks.Task.FromResult(
                                Error(ShellBackendFailure.Uncertain "the shell session record is unavailable")
                            )
                    | Terminate(session, wait) ->
                        match backend.OperationState(session, action) with
                        | ShellOperationState.Absent
                        | ShellOperationState.Queued
                        | ShellOperationState.Applied -> backend.TerminateAsync(action, session, wait, cancellation)
                        | ShellOperationState.Refused failure ->
                            System.Threading.Tasks.Task.FromResult(Error(ShellBackendFailure.Refused failure))
                        | ShellOperationState.Uncertain failure ->
                            System.Threading.Tasks.Task.FromResult(Error(ShellBackendFailure.Uncertain failure))
                        | ShellOperationState.SessionMissing ->
                            System.Threading.Tasks.Task.FromResult(
                                Error(ShellBackendFailure.Uncertain "the shell session record is unavailable")
                            )
                    | Run(_, _, _, true) ->
                        System.Threading.Tasks.Task.FromResult(
                            Error(ShellBackendFailure.Refused "terminal mode is unavailable in the pipe adapter")
                        )

                return complete result
            }

        let parsed operationId effect =
            match effect with
            | Effect.CallTool request ->
                match OperationId.tryParse operationId, parse (ToolRequest.input request) with
                | Error _, _ ->
                    Error(EffectResult.Unknown(diagnostic contentLimits "uncertain" "invalid operation identity"))
                | _, Error failure -> Error(EffectResult.Refused(diagnostic contentLimits "refused" failure))
                | Ok action, Ok input -> Ok(action, input)
            | _ -> Error(EffectResult.Refused(diagnostic contentLimits "refused" "shell handles only tool calls"))

        { adapter = "local:shell"
          policy = AttemptPolicy.AtMostOnce
          recover =
            Some(fun operationId effect cancellation ->
                task {
                    match parsed operationId effect with
                    | Error result -> return Some result
                    | Ok(action, input) ->
                        let! result = recover operationId action input cancellation
                        return Some result
                })
          execute =
            fun operationId effect cancellation ->
                task {
                    match parsed operationId effect with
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
                Path.Combine(Path.GetDirectoryName(AgentStore.databasePath store), "shell-sessions")

            let backend =
                ShellWorker.Backend(
                    root,
                    ShellAuthority.program authority,
                    ShellAuthority.arguments authority,
                    workerLimits,
                    store
                )

            Ok
                { name = "shell"
                  description =
                    "Run, interact with, or terminate a durable command session through the configured unconfined pipe adapter. Input is exact UTF-8; terminal mode is unavailable."
                  inputSchema =
                    """{"oneOf":[{"type":"object","additionalProperties":false,"required":["operation","command"],"properties":{"operation":{"const":"run"},"command":{"type":"string","minLength":1},"cwd":{"type":"string"},"wait_ms":{"type":"integer","minimum":0},"terminal":{"type":"boolean"}}},{"type":"object","additionalProperties":false,"required":["operation","session"],"properties":{"operation":{"const":"interact"},"session":{"type":"string","minLength":1},"input":{"type":"string"},"eof":{"type":"boolean"},"wait_ms":{"type":"integer","minimum":0}}},{"type":"object","additionalProperties":false,"required":["operation","session"],"properties":{"operation":{"const":"terminate"},"session":{"type":"string","minLength":1},"wait_ms":{"type":"integer","minimum":0}}}]}"""
                  handler = handler localLimits contentLimits authority clock store backend }
