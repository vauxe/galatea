namespace Galatea.App

open System
open System.IO
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open Galatea.Core
open Galatea.Runtime

[<RequireQualifiedAccess; StructuredFormatDisplay("{Message}")>]
type ShellFailure =
    | UnsupportedPlatform
    | InvalidContentLimits
    | InvalidObservationLimit

    member this.Message =
        match this with
        | ShellFailure.UnsupportedPlatform -> "The durable shell is unavailable on this platform."
        | ShellFailure.InvalidContentLimits -> "The shell content limits are invalid."
        | ShellFailure.InvalidObservationLimit -> "The shell observation limit is invalid."

module Shell =

    let private operations: ToolContracts.Operation list =
        [ { name = "run"
            required = [ "command" ]
            optional = [ "cwd"; "wait_ms" ] }
          { name = "interact"
            required = [ "session" ]
            optional = [ "input"; "eof"; "wait_ms" ] }
          { name = "terminate"
            required = [ "session" ]
            optional = [ "wait_ms" ] } ]

    type private Request =
        | Run of command: string * workingDirectory: string option * waitMilliseconds: int
        | Interact of session: string * input: byte[] option * eof: bool * waitMilliseconds: int
        | Terminate of session: string * waitMilliseconds: int

    let private diagnostic (limits: ContentLimits) (status: string) (reason: string) =
        let root = JsonObject()
        root["status"] <- JsonValue.Create status
        root["transport"] <- JsonValue.Create "pipe"
        root["tool"] <- JsonValue.Create "shell"

        root["next_action"] <-
            JsonValue.Create(
                if status = "indeterminate" then
                    "Inspect the known session handle and external state before repeating an action; effects may already have occurred."
                else
                    "Review the reason and current session state before choosing another action."
            )

        root["reason"] <- JsonValue.Create(UnicodeText.prefixUtf8Bytes 384L reason)

        root.ToJsonString()
        |> Content.text limits
        |> Result.defaultWith (fun _ ->
            Content.text limits "{\"status\":\"unavailable\"}"
            |> Result.defaultWith (fun failure -> invalidOp ("invalid shell diagnostic: " + failure)))
        |> Problem.create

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

        if
            value.ValueKind = JsonValueKind.Number
            && value.TryGetInt32(&parsed)
            && parsed >= 0
            && parsed <= 60000
        then
            Ok parsed
        else
            Error(sprintf "field '%s' must be an integer from 0 through 60000" name)

    let private optional (name: string) parse (root: JsonElement) =
        match root.TryGetProperty name with
        | false, _ -> Ok None
        | true, value -> parse name value |> Result.map Some

    let private parseRun (root: JsonElement) =
        match
            required "command" root |> Result.bind (nonBlank "command"),
            optional "cwd" stringValue root,
            optional "wait_ms" integer32 root
        with
        | Ok command, Ok directory, Ok wait -> Ok(Run(command, directory, Option.defaultValue 0 wait))
        | Error failure, _, _
        | _, Error failure, _
        | _, _, Error failure -> Error failure

    let private parseInteract (root: JsonElement) =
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
        match required "session" root |> Result.bind (nonBlank "session"), optional "wait_ms" integer32 root with
        | Ok session, Ok wait when ShellWorkerStore.validSession session ->
            Ok(Terminate(session, Option.defaultValue 0 wait))
        | Ok _, Ok _ -> Error "field 'session' is not a shell session identity"
        | Error failure, _
        | _, Error failure -> Error failure

    let private parse input =
        ToolContracts.parseOperation "shell" operations input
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
        | ShellCommandState.Lost reason ->
            root["state_reason"] <- JsonValue.Create(UnicodeText.prefixUtf8Bytes 384L reason)
        | ShellCommandState.Running
        | ShellCommandState.Terminated None -> ()

        match ShellSnapshot.captureState snapshot with
        | ShellCaptureState.Complete -> root["capture_state"] <- JsonValue.Create "complete"
        | ShellCaptureState.Incomplete(offset, reason) ->
            root["capture_state"] <- JsonValue.Create "incomplete"
            root["first_missing_byte"] <- JsonValue.Create offset
            root["capture_reason"] <- JsonValue.Create(UnicodeText.prefixUtf8Bytes 384L reason)

        root["input_closed"] <- JsonValue.Create(ShellSnapshot.inputClosed snapshot)
        root["output_start"] <- JsonValue.Create(ShellSnapshot.outputStart snapshot)
        root["output_end"] <- JsonValue.Create(ShellSnapshot.outputEnd snapshot)
        root["more_output"] <- JsonValue.Create(ShellSnapshot.moreOutput snapshot)
        root["ownership_complete"] <- JsonValue.Create(ShellSnapshot.ownershipComplete snapshot)

        if ShellSnapshot.moreOutput snapshot || state = ShellCommandState.Running then
            root["next_read"] <-
                JsonSerializer.SerializeToNode(
                    {| operation = "interact"
                       session = ShellSnapshot.session snapshot
                       wait_ms = 0 |}
                )

        root["output_delivery"] <- JsonValue.Create delivery
        root.ToJsonString()

    let private resultContent (limits: ContentLimits) (store: Store) (snapshot: ShellSnapshot) =
        let output = ShellSnapshot.output snapshot

        if output.Length = 0 then
            metadata snapshot "none" |> Content.text limits
        else
            let inlineResult =
                try
                    match
                        ExactText.tryCreate limits.maxInlineUtf8Bytes (metadata snapshot "inline_text"),
                        ExactText.tryCreate limits.maxInlineUtf8Bytes (Utf8.decode output)
                    with
                    | Ok header, Ok body ->
                        AgentContent.tryCreate limits [ ContentPart.Text header; ContentPart.Text body ]
                        |> Result.mapError Failures.describe
                        |> Some
                    | _ -> None
                with :? DecoderFallbackException ->
                    None

            match inlineResult with
            | Some(Ok content) -> Ok content
            | _ ->
                let reference = store.CaptureContent(limits, "application/octet-stream", output)

                ExactText.tryCreate limits.maxInlineUtf8Bytes (metadata snapshot "content_ref")
                |> Result.mapError Failures.describe
                |> Result.bind (fun header ->
                    AgentContent.tryCreate limits [ ContentPart.Text header; ContentPart.Reference reference ]
                    |> Result.mapError Failures.describe)

    let private workingDirectory localLimits authority (context: OperationContext) requested =
        LocalFilePath.resolve
            localLimits
            (ShellAuthority.local authority)
            context.binding.workingDirectory
            (Option.defaultValue "." requested)
        |> Result.mapError (fun failure -> Failures.describe failure.reason)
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
                | Ok content -> CallOutcome.Returned(ToolOutput.Content(Some content))
                | Error failure -> CallOutcome.Indeterminate(diagnostic contentLimits "indeterminate" failure)

        let invoke context action input cancellation =
            task {
                let! result =
                    match input with
                    | Run(command, requested, wait) ->
                        match workingDirectory localLimits authority context requested with
                        | Ok directory -> backend.StartAsync(action, directory, command, wait, cancellation)
                        | Error failure ->
                            System.Threading.Tasks.Task.FromResult(Error(ShellBackendFailure.Refused failure))
                    | Interact(session, bytes, eof, wait) ->
                        backend.InteractAsync(action, session, bytes, eof, wait, cancellation)
                    | Terminate(session, wait) -> backend.TerminateAsync(action, session, wait, cancellation)

                return complete result
            }

        let declaration =
            ToolContracts.operationDeclaration
                "shell"
                ("Run, interact with, or terminate a durable command session through "
                 + ShellAuthority.description authority
                 + ". run requires command; interact and terminate require the returned session handle. Empty interact polls output. Commands use pipes, not a terminal. Commands remain addressable across turns while the host runs. After host exit, inspect retained state without replay.")
                """{"type":"object","properties":{"operation":{"type":"string","enum":["run","interact","terminate"]},"command":{"type":"string"},"cwd":{"type":"string"},"wait_ms":{"type":"integer","minimum":0,"maximum":60000},"session":{"type":"string"},"input":{"type":"string"},"eof":{"type":"boolean"}},"required":["operation"],"additionalProperties":false}"""
                operations

        let fullScope (binding: SessionBinding) =
            let root = LocalAuthority.root (ShellAuthority.local authority)

            binding.readScope |> List.exists (fun scope -> LocalFilePath.within scope root)
            && binding.writeScope |> List.exists (fun scope -> LocalFilePath.within scope root)

        let validate (context: OperationContext) input =
            let current =
                store.Session context.session
                |> Result.defaultWith invalidOp
                |> Option.defaultWith (fun () -> invalidOp "Session is unavailable.")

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

        let dispatch context call cancellation =
            task {
                match parse call.arguments with
                | Error reason ->
                    return CallOutcome.Refused(ToolContracts.refusal contentLimits "shell" "invalid_arguments" reason)
                | Ok input ->
                    match validate context input with
                    | Error reason -> return CallOutcome.Refused(diagnostic contentLimits "refused" reason)
                    | Ok() -> return! invoke context context.callId input cancellation
            }

        { declaration = declaration
          isAvailable = fun session -> fullScope session.binding
          resources =
            (fun callId call ->
                parse call.arguments
                |> Result.mapError (ToolContracts.diagnosticText "shell" "invalid_arguments")
                |> Result.map (function
                    | Run _ -> ShellWorker.deriveSession callId
                    | Interact(session, _, _, _)
                    | Terminate(session, _) -> session)
                |> Result.map (fun session -> CallResources.execution (Some("shell:" + session))))

          execute = dispatch }

    type Mount =
        { adapter: ToolAdapter
          close: unit -> unit }

        interface IDisposable with
            member this.Dispose() = this.close ()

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

            Ok
                { adapter = handler localLimits contentLimits authority store backend
                  close = backend.Close }
