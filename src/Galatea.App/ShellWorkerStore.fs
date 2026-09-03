namespace Galatea.App

open System
open System.Diagnostics
open System.Globalization
open System.IO
open System.Runtime.InteropServices
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

module internal ShellWorkerStore =

    [<Literal>]
    let internal workerArgument = "__galatea_target_shell_worker_v1"

    [<Literal>]
    let internal workerEnvironment = "GALATEA_TARGET_SHELL_WORKER_V1"

    [<Literal>]
    let internal workerEnvironmentValue = "authorized"

    [<Literal>]
    let internal stateFileName = "state.json"

    [<Literal>]
    let internal launchFileName = "launch.json"

    [<Literal>]
    let internal controlFileName = "control.json"

    [<Literal>]
    let internal consumerFileName = "consumer.json"

    type internal Launch =
        { session: string
          actionId: OperationId
          program: string
          arguments: string list
          workingDirectory: string
          terminationIsConclusive: bool
          maximumBufferedOutputBytes: int64
          maximumInputBytes: int64 }

    type internal WorkerState =
        { revision: int64
          status: string
          workerPid: int
          workerStartTicks: int64
          childPid: int option
          startedAt: int64
          inputClosed: bool
          capturedBytes: int64
          firstMissingByte: int64 option
          captureReason: string option
          exitCode: int option
          ownershipComplete: bool
          reason: string option }

    type internal ControlRequest =
        { sequence: int64
          operationId: string
          operation: string
          input: byte[] option
          eof: bool }

    type internal Acknowledgement =
        { status: string
          reason: string option }

    type internal Observation =
        { actionId: OperationId
          startOffset: int64
          endOffset: int64 }

    module internal Native =
        [<DllImport("libc", EntryPoint = "open", SetLastError = true)>]
        extern int openDirectory(string path, int flags)

        [<DllImport("libc", EntryPoint = "fsync", SetLastError = true)>]
        extern int fsyncDirectory(int descriptor)

        [<DllImport("libc", EntryPoint = "close", SetLastError = true)>]
        extern int closeDirectory(int descriptor)

        [<DllImport("libc", EntryPoint = "kill", SetLastError = true)>]
        extern int signalProcess(int processId, int signal)

        [<DllImport("libc", EntryPoint = "prctl", SetLastError = true)>]
        extern int configureProcess(int option, unativeint arg2, unativeint arg3, unativeint arg4, unativeint arg5)

        [<DllImport("libc", EntryPoint = "waitpid", SetLastError = true)>]
        extern int waitForChild(int processId, int& status, int options)

    module internal Durable =

        let private pathPart label path value =
            value
            |> Option.ofObj
            |> Option.defaultWith (fun () -> invalidOp (sprintf "path has no %s: %s" label path))

        let private parentDirectory (path: string) =
            pathPart "parent directory" path (Path.GetDirectoryName path)

        let private fileName (path: string) =
            pathPart "file name" path (Path.GetFileName path)

        let syncDirectory (directory: string) =
            if not (OperatingSystem.IsWindows()) then
                let descriptor = Native.openDirectory (directory, 0)

                if descriptor < 0 then
                    raise (IOException("could not open durable shell directory"))

                try
                    if Native.fsyncDirectory descriptor <> 0 then
                        raise (IOException("could not flush durable shell directory"))
                finally
                    Native.closeDirectory descriptor |> ignore

        let ensureDirectory (path: string) =
            if not (Directory.Exists path) then
                let parent = Path.GetDirectoryName path |> Option.ofObj
                Directory.CreateDirectory path |> ignore

                parent
                |> Option.filter (String.IsNullOrEmpty >> not)
                |> Option.iter syncDirectory

        let internal writeTemp (path: string) (bytes: byte[]) =
            let directory = parentDirectory path
            ensureDirectory directory

            let temporary =
                Path.Combine(directory, "." + fileName path + "." + Guid.NewGuid().ToString("N") + ".tmp")

            try
                let write () =
                    use stream =
                        new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)

                    stream.Write(bytes, 0, bytes.Length)
                    stream.Flush true

                write ()
                temporary
            with _ ->
                try
                    if File.Exists temporary then
                        File.Delete temporary
                with _ ->
                    ()

                reraise ()

        let writeReplacing (path: string) (bytes: byte[]) =
            let temporary = writeTemp path bytes

            try
                File.Move(temporary, path, true)
                syncDirectory (parentDirectory path)
            finally
                try
                    if File.Exists temporary then
                        File.Delete temporary
                with _ ->
                    ()

        let writeNew (path: string) (bytes: byte[]) =
            let temporary = writeTemp path bytes

            try
                File.Move(temporary, path, false)
                syncDirectory (parentDirectory path)
            finally
                try
                    if File.Exists temporary then
                        File.Delete temporary
                with _ ->
                    ()

        let append (path: string) (bytes: byte[]) (count: int) =
            if count > 0 then
                use stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read)

                stream.Write(bytes, 0, count)
                stream.Flush true

        let writeJsonReplacing path (value: JsonObject) =
            value.ToJsonString() |> Utf8.encode |> writeReplacing path

        let writeJsonNew path (value: JsonObject) =
            value.ToJsonString() |> Utf8.encode |> writeNew path

        let readBytes (maximum: int) (path: string) =
            BoundedIO.readFile maximum "shell state" path

    let internal sessionPath root session = Path.Combine(root, session)
    let internal statePath directory = Path.Combine(directory, stateFileName)
    let internal launchPath directory = Path.Combine(directory, launchFileName)

    let internal controlPath directory =
        Path.Combine(directory, controlFileName)

    let internal consumerPath directory =
        Path.Combine(directory, consumerFileName)

    let internal outputDirectory directory = Path.Combine(directory, "output")

    let internal outputSegmentPath directory (startOffset: int64) =
        Path.Combine(outputDirectory directory, startOffset.ToString("D20", CultureInfo.InvariantCulture) + ".bin")

    let internal outputSegments directory =
        if not (Directory.Exists(outputDirectory directory)) then
            []
        else
            Directory.EnumerateFiles(outputDirectory directory, "*.bin")
            |> Seq.map (fun path ->
                let name =
                    Path.GetFileNameWithoutExtension path
                    |> Option.ofObj
                    |> Option.defaultWith (fun () -> invalidOp ("output segment has no file name: " + path))

                match Int64.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture) with
                | true, startOffset when startOffset >= 0L -> startOffset, path, FileInfo(path).Length
                | _ -> invalidOp "stored shell output segment has an invalid identity")
            |> Seq.sortBy (fun (startOffset, _, _) -> startOffset)
            |> List.ofSeq

    let internal requestDirectory directory = Path.Combine(directory, "requests")

    let internal acknowledgementDirectory directory =
        Path.Combine(directory, "acknowledgements")

    let internal observationDirectory directory = Path.Combine(directory, "observations")
    let internal clientLockPath directory = Path.Combine(directory, ".client.lock")

    let internal addString (target: JsonObject) (name: string) (value: string) = target[name] <- JsonValue.Create value

    let internal addInt64 (target: JsonObject) (name: string) (value: int64) = target[name] <- JsonValue.Create value

    let internal addBool (target: JsonObject) (name: string) (value: bool) = target[name] <- JsonValue.Create value

    let internal boundedStateText value =
        match ExactText.tryCreate 4096L value with
        | Ok text -> ExactText.value text
        | Error _ -> "shell failure detail exceeded the durable state bound"

    let internal optionalInt (root: JsonElement) (name: string) =
        match root.TryGetProperty name with
        | true, value when value.ValueKind = JsonValueKind.Number -> Some(value.GetInt32())
        | _ -> None

    let internal optionalInt64 (root: JsonElement) (name: string) =
        match root.TryGetProperty name with
        | true, value when value.ValueKind = JsonValueKind.Number -> Some(value.GetInt64())
        | _ -> None

    let internal optionalString (root: JsonElement) (name: string) =
        match root.TryGetProperty name with
        | true, value when value.ValueKind = JsonValueKind.String -> value.GetString() |> Option.ofObj
        | _ -> None

    let internal requiredString (root: JsonElement) (name: string) =
        match root.GetProperty(name).GetString() |> Option.ofObj with
        | Some value -> value
        | None -> invalidOp (sprintf "shell record field '%s' is not a string" name)

    let internal parseDocument (path: string) =
        JsonDocument.Parse(Durable.readBytes 1_048_576 path)

    let internal launchJson (launch: Launch) =
        let root = JsonObject()
        addInt64 root "version" 1L
        addString root "session" launch.session
        addString root "action_id" (OperationId.toText launch.actionId)
        addString root "program" launch.program
        addString root "working_directory" launch.workingDirectory
        addBool root "termination_is_conclusive" launch.terminationIsConclusive
        addInt64 root "maximum_buffered_output_bytes" launch.maximumBufferedOutputBytes
        addInt64 root "maximum_input_bytes" launch.maximumInputBytes
        let arguments = JsonArray()

        launch.arguments
        |> List.iter (fun argument -> arguments.Add(JsonValue.Create argument))

        root["arguments"] <- arguments
        root

    let internal readLaunch directory =
        use document = parseDocument (launchPath directory)
        let root = document.RootElement

        if root.GetProperty("version").GetInt32() <> 1 then
            invalidOp "unsupported shell launch record"

        { session = requiredString root "session"
          actionId =
            OperationId.tryParse (requiredString root "action_id")
            |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid shell launch action: %A" failure))
          program = requiredString root "program"
          arguments =
            root.GetProperty("arguments").EnumerateArray()
            |> Seq.map (fun value ->
                value.GetString()
                |> Option.ofObj
                |> Option.defaultWith (fun () -> invalidOp "shell launch argument is not a string"))
            |> List.ofSeq
          workingDirectory = requiredString root "working_directory"
          terminationIsConclusive = root.GetProperty("termination_is_conclusive").GetBoolean()
          maximumBufferedOutputBytes = root.GetProperty("maximum_buffered_output_bytes").GetInt64()
          maximumInputBytes = root.GetProperty("maximum_input_bytes").GetInt64() }

    let internal stateJson (state: WorkerState) =
        let root = JsonObject()
        addInt64 root "version" 1L
        addInt64 root "revision" state.revision
        addString root "status" state.status
        addInt64 root "worker_pid" (int64 state.workerPid)
        addInt64 root "worker_start_ticks" state.workerStartTicks
        state.childPid |> Option.iter (int64 >> addInt64 root "child_pid")
        addInt64 root "started_at" state.startedAt
        addBool root "input_closed" state.inputClosed
        addInt64 root "captured_bytes" state.capturedBytes
        state.firstMissingByte |> Option.iter (addInt64 root "first_missing_byte")

        state.captureReason
        |> Option.map boundedStateText
        |> Option.iter (addString root "capture_reason")

        state.exitCode |> Option.iter (int64 >> addInt64 root "exit_code")
        addBool root "ownership_complete" state.ownershipComplete

        state.reason
        |> Option.map boundedStateText
        |> Option.iter (addString root "reason")

        root

    let internal writeState (directory: string) (state: WorkerState) =
        stateJson state |> Durable.writeJsonReplacing (statePath directory)

    let internal readState directory =
        use document = parseDocument (statePath directory)
        let root = document.RootElement

        if root.GetProperty("version").GetInt32() <> 1 then
            invalidOp "unsupported shell state"

        { revision = root.GetProperty("revision").GetInt64()
          status = requiredString root "status"
          workerPid = root.GetProperty("worker_pid").GetInt32()
          workerStartTicks = root.GetProperty("worker_start_ticks").GetInt64()
          childPid = optionalInt root "child_pid"
          startedAt = root.GetProperty("started_at").GetInt64()
          inputClosed = root.GetProperty("input_closed").GetBoolean()
          capturedBytes = root.GetProperty("captured_bytes").GetInt64()
          firstMissingByte = optionalInt64 root "first_missing_byte"
          captureReason = optionalString root "capture_reason"
          exitCode = optionalInt root "exit_code"
          ownershipComplete = root.GetProperty("ownership_complete").GetBoolean()
          reason = optionalString root "reason" }

    let internal initialState () =
        { revision = 0L
          status = "starting"
          workerPid = 0
          workerStartTicks = 0L
          childPid = None
          startedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
          inputClosed = false
          capturedBytes = 0L
          firstMissingByte = None
          captureReason = None
          exitCode = None
          ownershipComplete = false
          reason = None }

    let internal controlJson nextSequence =
        let root = JsonObject()
        addInt64 root "version" 1L
        addInt64 root "next_sequence" nextSequence
        root

    let internal readNextSequence directory =
        use document = parseDocument (controlPath directory)
        let root = document.RootElement

        if root.GetProperty("version").GetInt32() <> 1 then
            invalidOp "unsupported shell control record"

        root.GetProperty("next_sequence").GetInt64()

    let internal consumerJson consumed =
        let root = JsonObject()
        addInt64 root "version" 1L
        addInt64 root "consumed_bytes" consumed
        root

    let internal readConsumed directory =
        use document = parseDocument (consumerPath directory)
        let root = document.RootElement

        if root.GetProperty("version").GetInt32() <> 1 then
            invalidOp "unsupported shell consumer record"

        root.GetProperty("consumed_bytes").GetInt64()

    let internal acknowledgementPath directory operationId =
        Path.Combine(acknowledgementDirectory directory, operationId + ".json")

    let internal observationPath directory operationId =
        Path.Combine(observationDirectory directory, operationId + ".json")

    let internal requestPattern operationId = "*-" + operationId + ".json"

    let internal requestJson (request: ControlRequest) =
        let root = JsonObject()
        addInt64 root "version" 1L
        addInt64 root "sequence" request.sequence
        addString root "operation_id" request.operationId
        addString root "operation" request.operation
        addBool root "eof" request.eof

        request.input
        |> Option.iter (Convert.ToBase64String >> addString root "input_base64")

        root

    let internal readRequest path =
        use document = parseDocument path
        let root = document.RootElement

        if root.GetProperty("version").GetInt32() <> 1 then
            invalidOp "unsupported shell request"

        { sequence = root.GetProperty("sequence").GetInt64()
          operationId = requiredString root "operation_id"
          operation = requiredString root "operation"
          input = optionalString root "input_base64" |> Option.map Convert.FromBase64String
          eof = root.GetProperty("eof").GetBoolean() }

    let internal acknowledgementJson (status: string) (reason: string option) =
        let root = JsonObject()
        addInt64 root "version" 1L
        addString root "status" status
        reason |> Option.map boundedStateText |> Option.iter (addString root "reason")
        root

    let internal readAcknowledgement path : Acknowledgement =
        use document = parseDocument path
        let root = document.RootElement

        if root.GetProperty("version").GetInt32() <> 1 then
            invalidOp "unsupported shell acknowledgement"

        { status = requiredString root "status"
          reason = optionalString root "reason" }

    let internal observationJson (observation: Observation) =
        let root = JsonObject()
        addInt64 root "version" 1L
        addString root "action_id" (OperationId.toText observation.actionId)
        addInt64 root "start_offset" observation.startOffset
        addInt64 root "end_offset" observation.endOffset
        root

    let internal readObservation path =
        use document = parseDocument path
        let root = document.RootElement

        if root.GetProperty("version").GetInt32() <> 1 then
            invalidOp "unsupported shell observation"

        { actionId =
            OperationId.tryParse (requiredString root "action_id")
            |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid shell observation action: %A" failure))
          startOffset = root.GetProperty("start_offset").GetInt64()
          endOffset = root.GetProperty("end_offset").GetInt64() }

    let internal validSession (value: string) =
        value.Length = 72
        && value.StartsWith("session_", StringComparison.Ordinal)
        && (value.Substring(8)
            |> Seq.forall (fun character ->
                character >= '0' && character <= '9' || character >= 'a' && character <= 'f'))

    let deriveSession actionId =
        OperationId.toText actionId
        |> Utf8.encode
        |> SHA256.HashData
        |> Convert.ToHexString
        |> _.ToLowerInvariant()
        |> fun digest -> "session_" + digest
