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

module internal ShellWorkerProcess =

    open ShellWorkerStore

    [<Literal>]
    let private setChildSubreaper = 36

    [<Literal>]
    let private waitNoHang = 1

    type private TerminationRequest =
        { requestedAt: DateTimeOffset
          reason: string
          exitedBeforeRequest: bool }

    let internal processStartTicks (candidate: Process) =
        if OperatingSystem.IsLinux() || OperatingSystem.IsAndroid() then
            let stat = File.ReadAllText(sprintf "/proc/%d/stat" candidate.Id)
            let commandEnd = stat.LastIndexOf(')')

            if commandEnd < 0 || commandEnd + 2 >= stat.Length then
                invalidOp "could not read shell worker process identity"

            let fields =
                stat.Substring(commandEnd + 2).Split(' ', StringSplitOptions.RemoveEmptyEntries)

            if fields.Length <= 19 then
                invalidOp "shell worker process identity is incomplete"

            Int64.Parse(fields.[19], NumberStyles.None, CultureInfo.InvariantCulture)
        else
            candidate.StartTime.ToUniversalTime().Ticks

    let internal workerAlive state =
        if state.workerPid <= 0 || state.workerStartTicks <= 0L then
            false
        else
            try
                use candidate = Process.GetProcessById state.workerPid
                not candidate.HasExited && processStartTicks candidate = state.workerStartTicks
            with
            | :? ArgumentException
            | :? InvalidOperationException
            | :? IOException
            | :? UnauthorizedAccessException -> false

    let internal signalGroup processId signal =
        if OperatingSystem.IsLinux() || OperatingSystem.IsAndroid() then
            Native.signalProcess (-processId, signal) = 0
        else
            false

    let private signalProcess processId signal =
        Native.signalProcess (processId, signal) = 0

    let private enableChildSubreaper () =
        if
            (OperatingSystem.IsLinux() || OperatingSystem.IsAndroid())
            && Native.configureProcess (setChildSubreaper, 1un, 0un, 0un, 0un) <> 0
        then
            raise (
                IOException(
                    sprintf "could not establish shell descendant ownership: errno %d" (Marshal.GetLastPInvokeError())
                )
            )

    let private processIsLive processId =
        try
            let stat = File.ReadAllText(sprintf "/proc/%d/stat" processId)
            let commandEnd = stat.LastIndexOf(')')

            if commandEnd < 0 || commandEnd + 2 >= stat.Length then
                invalidOp "could not inspect an owned shell descendant"

            let state = stat.[commandEnd + 2]

            if state = 'Z' || state = 'X' then
                // Reap adopted exits without racing the root process owned by System.Diagnostics.Process.
                let mutable status = 0
                Native.waitForChild (processId, &status, waitNoHang) |> ignore
                false
            else
                true
        with
        | :? FileNotFoundException
        | :? DirectoryNotFoundException -> false

    let private ownedDescendants rootProcessId =
        Directory.EnumerateDirectories "/proc/self/task"
        |> Seq.collect (fun taskDirectory ->
            try
                File
                    .ReadAllText(Path.Combine(taskDirectory, "children"))
                    .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                |> Seq.choose (fun value ->
                    match Int32.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture) with
                    | true, processId when processId > 0 && processId <> rootProcessId -> Some processId
                    | _ -> None)
            with
            | :? FileNotFoundException
            | :? DirectoryNotFoundException -> Seq.empty)
        |> Seq.distinct
        |> Seq.filter processIsLive
        |> List.ofSeq

    let private signalOwnedProcessSet rootProcessId signal =
        signalGroup rootProcessId signal |> ignore

        ownedDescendants rootProcessId
        |> List.iter (fun processId -> signalProcess processId signal |> ignore)

    let internal workerProcessStartInfo directory =
        let assembly = typeof<ShellWorkerLimits>.Assembly.Location

        let assemblyDirectory =
            Path.GetDirectoryName assembly
            |> Option.ofObj
            |> Option.defaultWith (fun () -> invalidOp ("application assembly has no parent directory: " + assembly))

        let appHost =
            Path.Combine(
                assemblyDirectory,
                if OperatingSystem.IsWindows() then
                    "Galatea.App.exe"
                else
                    "Galatea.App"
            )

        let info = ProcessStartInfo()

        if File.Exists appHost then
            info.FileName <- appHost
        else
            info.FileName <- "dotnet"
            info.ArgumentList.Add assembly

        info.ArgumentList.Add workerArgument
        info.ArgumentList.Add directory
        info.UseShellExecute <- false
        info.CreateNoWindow <- true
        info.RedirectStandardInput <- true
        info.RedirectStandardOutput <- true
        info.RedirectStandardError <- true
        info.Environment[workerEnvironment] <- workerEnvironmentValue
        info

    let internal commandStartInfo launch =
        let info = ProcessStartInfo()

        if OperatingSystem.IsLinux() || OperatingSystem.IsAndroid() then
            info.FileName <- "/usr/bin/setsid"
            info.ArgumentList.Add "/bin/sh"
            info.ArgumentList.Add "-c"
            info.ArgumentList.Add "exec \"$@\" 2>&1"
            info.ArgumentList.Add "galatea-shell"
            info.ArgumentList.Add launch.program
        else
            info.FileName <- launch.program

        launch.arguments |> List.iter info.ArgumentList.Add
        info.WorkingDirectory <- launch.workingDirectory
        info.UseShellExecute <- false
        info.CreateNoWindow <- true
        info.RedirectStandardInput <- true
        info.RedirectStandardOutput <- true
        info.RedirectStandardError <- true
        info.Environment.Remove workerEnvironment |> ignore
        info

    let internal setLost directory reason =
        let current = readState directory

        if current.status = "starting" || current.status = "running" then
            let durableCaptured =
                try
                    outputSegments directory
                    |> List.map (fun (startOffset, _, byteLength) -> startOffset + byteLength)
                    |> List.fold max current.capturedBytes
                with _ ->
                    current.capturedBytes

            { current with
                revision = current.revision + 1L
                status = "lost"
                capturedBytes = max current.capturedBytes durableCaptured
                ownershipComplete = false
                reason = Some reason }
            |> writeState directory

    let internal runWorker directory =
        task {
            let launch = readLaunch directory
            let storeDirectory = Path.GetFullPath(Path.Combine(directory, "..", ".."))

            let ownerStopReason () =
                match Store.callOwnerEnded storeDirectory launch.actionId with
                | Ok false -> None
                | Ok true -> Some "owning Session has ended"
                | Error reason -> Some("cannot verify the owning Session: " + reason)

            let gate = obj ()
            let currentProcess = Process.GetCurrentProcess()

            let mutable state =
                { readState directory with
                    revision = 1L
                    workerPid = currentProcess.Id
                    workerStartTicks = processStartTicks currentProcess
                    startedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }

            let update change =
                lock gate (fun () ->
                    state <-
                        change state
                        |> fun next ->
                            { next with
                                revision = state.revision + 1L }

                    writeState directory state)

            let mutable reservedOutputBytes = 0L

            let outputSegmentBytes = min launch.maximumBufferedOutputBytes (1024L * 1024L)

            let collectConsumedSegments consumed =
                for startOffset, path, byteLength in outputSegments directory do
                    if startOffset + byteLength <= consumed then
                        try
                            File.Delete path
                        with
                        | :? IOException
                        | :? UnauthorizedAccessException -> ()

            let reserveOutput maximum =
                lock gate (fun () ->
                    let consumed = readConsumed directory

                    if consumed < 0L || consumed > state.capturedBytes then
                        invalidOp "shell output consumption is outside captured output"

                    collectConsumedSegments consumed

                    let available =
                        launch.maximumBufferedOutputBytes
                        - (state.capturedBytes - consumed)
                        - reservedOutputBytes

                    let reserved = int (min (int64 maximum) (max 0L available))
                    reservedOutputBytes <- reservedOutputBytes + int64 reserved
                    reserved)

            let completeOutputReservation reservation (buffer: byte[]) count =
                lock gate (fun () ->
                    if reservation < 1 || count < 0 || count > reservation then
                        invalidOp "shell output reservation is invalid"

                    reservedOutputBytes <- reservedOutputBytes - int64 reservation

                    if reservedOutputBytes < 0L then
                        invalidOp "shell output reservation accounting is invalid"

                    if count > 0 then
                        let mutable sourceOffset = 0
                        let mutable capturedThrough = state.capturedBytes

                        while sourceOffset < count do
                            let existing =
                                outputSegments directory
                                |> List.tryLast
                                |> Option.filter (fun (startOffset, _, byteLength) ->
                                    startOffset + byteLength = capturedThrough && byteLength < outputSegmentBytes)

                            let path, available, append =
                                match existing with
                                | Some(_, path, byteLength) -> path, outputSegmentBytes - byteLength, true
                                | None -> outputSegmentPath directory capturedThrough, outputSegmentBytes, false

                            let writeCount = min (count - sourceOffset) (int available)

                            let bytes = buffer.AsSpan(sourceOffset, writeCount).ToArray()

                            if append then
                                Durable.append path bytes writeCount
                            else
                                Durable.writeNew path bytes

                            sourceOffset <- sourceOffset + writeCount
                            capturedThrough <- capturedThrough + int64 writeCount

                        state <-
                            { state with
                                revision = state.revision + 1L
                                capturedBytes = capturedThrough }

                        writeState directory state)

            let markCaptureLoss reason =
                update (fun current ->
                    if current.firstMissingByte.IsSome then
                        current
                    else
                        { current with
                            firstMissingByte = Some current.capturedBytes
                            captureReason = Some reason })

            use command = new Process(StartInfo = commandStartInfo launch)
            let mutable startAttempted = false
            let mutable termination: TerminationRequest option = None
            let mutable inputClosed = false
            use inputCancellation = new CancellationTokenSource()

            let closeInput () =
                if not inputClosed then
                    inputClosed <- true
                    inputCancellation.Cancel()
                    command.StandardInput.BaseStream.Dispose()
                    update (fun current -> { current with inputClosed = true })

            let terminate reason =
                if termination.IsNone then
                    let exitedBeforeRequest =
                        try
                            command.HasExited
                            && (not (OperatingSystem.IsLinux() || OperatingSystem.IsAndroid())
                                || List.isEmpty (ownedDescendants command.Id))
                        with _ ->
                            false

                    termination <-
                        Some
                            { requestedAt = DateTimeOffset.UtcNow
                              reason = reason
                              exitedBeforeRequest = exitedBeforeRequest }

                    try
                        closeInput ()
                    with _ ->
                        ()

                    try
                        if not exitedBeforeRequest then
                            if OperatingSystem.IsLinux() || OperatingSystem.IsAndroid() then
                                signalOwnedProcessSet command.Id 15
                            elif not command.HasExited then
                                command.Kill true
                    with _ ->
                        ()

            let acknowledge operationId status reason =
                let path = acknowledgementPath directory operationId

                if not (File.Exists path) then
                    acknowledgementJson status reason |> Durable.writeJsonNew path

            try
                ownerStopReason () |> Option.iter invalidOp
                enableChildSubreaper ()

                startAttempted <- true

                if not (command.Start()) then
                    invalidOp "shell command did not start"

                update (fun current ->
                    { current with
                        status = "running"
                        childPid = Some command.Id })

                let pump (stream: Stream) =
                    task {
                        let buffer = Array.zeroCreate<byte> 8192
                        let mutable reading = true
                        let mutable reservation = 0
                        let mutable stoppedForTermination = false

                        try
                            try
                                while reading do
                                    while reading && reservation = 0 do
                                        reservation <- reserveOutput buffer.Length

                                        if reservation = 0 then
                                            if termination.IsSome then
                                                stoppedForTermination <- true
                                                reading <- false
                                            else
                                                do! Task.Delay 20

                                    if reading then
                                        let held = reservation
                                        let! count = stream.ReadAsync(buffer.AsMemory(0, held))
                                        reservation <- 0
                                        completeOutputReservation held buffer count

                                        if count = 0 then
                                            reading <- false
                            with
                            | :? ObjectDisposedException when termination.IsSome -> ()
                            | :? IOException when termination.IsSome -> ()
                            | failure -> markCaptureLoss ("output capture failed: " + failure.Message)
                        finally
                            if reservation > 0 then
                                lock gate (fun () -> reservedOutputBytes <- reservedOutputBytes - int64 reservation)

                        return stoppedForTermination
                    }

                let pumps =
                    Task.WhenAll(
                        [| pump command.StandardOutput.BaseStream
                           pump command.StandardError.BaseStream |]
                    )

                let mutable rootExitCode = None
                let mutable finished = false

                let mutable pendingInput: (ControlRequest * Task<Result<unit, string>>) option =
                    None

                let writeInput request =
                    task {
                        try
                            match request.input with
                            | Some bytes ->
                                do!
                                    command.StandardInput.BaseStream.WriteAsync(
                                        bytes.AsMemory(),
                                        inputCancellation.Token
                                    )

                                do! command.StandardInput.BaseStream.FlushAsync(inputCancellation.Token)
                            | None -> ()

                            return Ok()
                        with failure ->
                            return Error("session input may be partial: " + failure.Message)
                    }

                let mutable ownerCheck: Task<string option> option = None
                let mutable nextOwnerCheck = Environment.TickCount64 + 1000L

                while not finished do
                    match pendingInput with
                    | Some(request, writing) when writing.IsCompleted ->
                        let! result = writing

                        match result with
                        | Ok() ->
                            if request.eof then
                                closeInput ()

                            acknowledge request.operationId "applied" None
                        | Error reason -> acknowledge request.operationId "indeterminate" (Some reason)

                        pendingInput <- None
                    | _ -> ()

                    for path in
                        (Directory.EnumerateFiles(requestDirectory directory, "*.json")
                         |> Seq.filter (fun path ->
                             let request = readRequest path
                             not (File.Exists(acknowledgementPath directory request.operationId)))
                         |> Seq.sortWith (fun left right -> StringComparer.Ordinal.Compare(left, right))) do
                        let request = readRequest path

                        match request.operation with
                        | "interact" when pendingInput.IsSome -> ()
                        | "interact" ->
                            if
                                request.input
                                |> Option.exists (fun value -> value.LongLength > launch.maximumInputBytes)
                            then
                                acknowledge request.operationId "refused" (Some "input exceeds session limit")
                            elif inputClosed || rootExitCode.IsSome then
                                acknowledge request.operationId "refused" (Some "session input is closed")
                            else
                                pendingInput <- Some(request, writeInput request)
                        | "terminate" ->
                            terminate "termination requested"
                            acknowledge request.operationId "applied" None
                        | _ -> acknowledge request.operationId "refused" (Some "unknown session operation")

                    if rootExitCode.IsNone && command.HasExited then
                        rootExitCode <- Some command.ExitCode

                        try
                            closeInput ()
                        with _ ->
                            ()

                    let ownedRunning =
                        if OperatingSystem.IsLinux() || OperatingSystem.IsAndroid() then
                            rootExitCode.IsNone || not (List.isEmpty (ownedDescendants command.Id))
                        else
                            not command.HasExited

                    if
                        rootExitCode.IsSome
                        && not ownedRunning
                        && pumps.IsCompleted
                        && pendingInput.IsNone
                    then
                        let! stoppedCapture = pumps

                        if Array.exists id stoppedCapture then
                            markCaptureLoss "termination stopped output capture at the unread buffer limit"

                        command.StandardOutput.BaseStream.Dispose()
                        command.StandardError.BaseStream.Dispose()

                        let naturalExit = termination |> Option.forall _.exitedBeforeRequest
                        let ownershipComplete = naturalExit || launch.terminationIsConclusive

                        let finalStatus =
                            if not ownershipComplete then "lost"
                            elif naturalExit then "exited"
                            else "terminated"

                        update (fun current ->
                            { current with
                                status = finalStatus
                                exitCode = rootExitCode
                                ownershipComplete = ownershipComplete
                                reason =
                                    termination
                                    |> Option.map (fun request ->
                                        if ownershipComplete then
                                            request.reason
                                        else
                                            "sandbox command termination could not be confirmed: " + request.reason) })

                        finished <- true
                    else
                        // Observe ownership without blocking pipe controls or replacing an observed natural exit.
                        match ownerCheck with
                        | Some checking when checking.IsCompleted ->
                            checking.GetAwaiter().GetResult() |> Option.iter terminate
                            ownerCheck <- None
                            nextOwnerCheck <- Environment.TickCount64 + 1000L
                        | None when termination.IsNone && Environment.TickCount64 >= nextOwnerCheck ->
                            ownerCheck <- Some(Task.Run(fun () -> ownerStopReason ()))
                        | _ -> ()

                        match termination with
                        | Some request when not request.exitedBeforeRequest && ownedRunning ->
                            let terminationAge = DateTimeOffset.UtcNow - request.requestedAt

                            signalOwnedProcessSet
                                command.Id
                                (if terminationAge > TimeSpan.FromSeconds 1.0 then 9 else 15)

                            if terminationAge > TimeSpan.FromSeconds 5.0 then
                                markCaptureLoss "termination did not stop the controlled process set"

                                try
                                    command.StandardOutput.BaseStream.Dispose()
                                    command.StandardError.BaseStream.Dispose()
                                with _ ->
                                    ()

                                update (fun current ->
                                    { current with
                                        status = "lost"
                                        ownershipComplete = false
                                        reason = Some("termination could not be confirmed: " + request.reason) })

                                finished <- true
                        | Some _
                        | None -> ()

                        if not finished then
                            do! Task.Delay 20

                return 0
            with failure ->
                try
                    terminate "worker failed"
                with _ ->
                    ()

                try
                    if OperatingSystem.IsLinux() || OperatingSystem.IsAndroid() then
                        signalOwnedProcessSet command.Id 9
                    elif not command.HasExited then
                        command.Kill true
                with _ ->
                    ()

                update (fun current ->
                    { current with
                        status = if startAttempted then "lost" else "terminated"
                        ownershipComplete = not startAttempted
                        inputClosed = not startAttempted || current.inputClosed
                        reason =
                            Some(
                                (if startAttempted then
                                     "shell worker failed: "
                                 else
                                     "command not started: ")
                                + failure.Message
                            ) })

                return 2
        }

    let tryRun (argv: string array) =
        if
            argv.Length = 2
            && String.Equals(argv.[0], workerArgument, StringComparison.Ordinal)
            && String.Equals(
                Environment.GetEnvironmentVariable workerEnvironment,
                workerEnvironmentValue,
                StringComparison.Ordinal
            )
        then
            let directory = Path.GetFullPath argv.[1]
            Some(runWorker directory |> fun work -> work.GetAwaiter().GetResult())
        else
            None
