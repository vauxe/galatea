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
        let assemblyDirectory = Path.GetDirectoryName assembly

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
                    let maximum = (readLaunch directory).maximumOutputBytes
                    min maximum (FileInfo(outputPath directory).Length)
                with _ ->
                    current.capturedBytes

            { current with
                revision = current.revision + 1L
                status = "lost"
                capturedBytes = max current.capturedBytes durableCaptured
                observedBytes = max current.observedBytes durableCaptured
                ownershipComplete = false
                reason = Some reason }
            |> writeState directory

    let internal runWorker directory =
        task {
            let launch = readLaunch directory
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

            let capture (buffer: byte[]) count =
                if count > 0 then
                    lock gate (fun () ->
                        let observedBefore = state.observedBytes
                        let mutable retained = 0
                        let mutable reason = state.captureReason
                        let mutable firstMissing = state.firstMissingByte

                        if firstMissing.IsNone && state.capturedBytes < launch.maximumOutputBytes then
                            retained <- int (min (int64 count) (launch.maximumOutputBytes - state.capturedBytes))

                            try
                                Durable.append (outputPath directory) buffer retained
                            with failure ->
                                retained <- 0
                                firstMissing <- Some observedBefore
                                reason <- Some("durable output write failed: " + failure.Message)

                        if retained < count && firstMissing.IsNone then
                            firstMissing <- Some(observedBefore + int64 retained)
                            reason <- Some "retained output limit reached"

                        state <-
                            { state with
                                revision = state.revision + 1L
                                capturedBytes = state.capturedBytes + int64 retained
                                observedBytes = state.observedBytes + int64 count
                                firstMissingByte = firstMissing
                                captureReason = reason }

                        writeState directory state)

            let markCaptureLoss reason =
                update (fun current ->
                    if current.firstMissingByte.IsSome then
                        current
                    else
                        { current with
                            firstMissingByte = Some current.observedBytes
                            captureReason = Some reason })

            use command = new Process(StartInfo = commandStartInfo launch)
            let mutable terminationRequested = false
            let mutable terminationRequestedAt = None
            let mutable terminationReason = None
            let mutable inputClosed = false

            let closeInput () =
                if not inputClosed then
                    inputClosed <- true
                    command.StandardInput.BaseStream.Dispose()
                    update (fun current -> { current with inputClosed = true })

            let terminate reason =
                if not terminationRequested then
                    terminationRequested <- true
                    terminationRequestedAt <- Some DateTimeOffset.UtcNow
                    terminationReason <- reason

                    try
                        closeInput ()
                    with _ ->
                        ()

                    try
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
                enableChildSubreaper ()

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

                        try
                            while reading do
                                let! count = stream.ReadAsync(buffer.AsMemory())

                                if count = 0 then reading <- false else capture buffer count
                        with
                        | :? ObjectDisposedException when terminationRequested -> ()
                        | :? IOException when terminationRequested -> ()
                        | failure -> markCaptureLoss ("output capture failed: " + failure.Message)
                    }

                let pumps =
                    Task.WhenAll(
                        [| pump command.StandardOutput.BaseStream :> Task
                           pump command.StandardError.BaseStream :> Task |]
                    )

                let mutable rootExitCode = None
                let mutable processedRequests = 0L
                let mutable finished = false

                while not finished do
                    for path in
                        (Directory.EnumerateFiles(requestDirectory directory, "*.json")
                         |> Seq.truncate (int launch.maximumRequests + 1)
                         |> Seq.sortWith (fun left right -> StringComparer.Ordinal.Compare(left, right))) do
                        let request = readRequest path
                        let ackPath = acknowledgementPath directory request.operationId

                        if not (File.Exists ackPath) then
                            if processedRequests >= launch.maximumRequests then
                                acknowledge request.operationId "refused" (Some "session request limit reached")
                            else
                                processedRequests <- processedRequests + 1L

                                match request.operation with
                                | "interact" ->
                                    if
                                        request.input
                                        |> Option.exists (fun value -> value.LongLength > launch.maximumInputBytes)
                                    then
                                        acknowledge request.operationId "refused" (Some "input exceeds session limit")
                                    elif inputClosed || rootExitCode.IsSome then
                                        acknowledge request.operationId "refused" (Some "session input is closed")
                                    else
                                        try
                                            request.input
                                            |> Option.iter (fun value ->
                                                command.StandardInput.BaseStream.Write(value, 0, value.Length)
                                                command.StandardInput.BaseStream.Flush())

                                            if request.eof then
                                                closeInput ()

                                            acknowledge request.operationId "applied" None
                                        with failure ->
                                            acknowledge
                                                request.operationId
                                                "uncertain"
                                                (Some("session input may be partial: " + failure.Message))
                                | "terminate" ->
                                    terminate (Some "termination requested")
                                    acknowledge request.operationId "applied" None
                                | _ -> acknowledge request.operationId "refused" (Some "unknown session operation")

                    if rootExitCode.IsNone && command.HasExited then
                        rootExitCode <- Some command.ExitCode

                        try
                            closeInput ()
                        with _ ->
                            ()

                    let elapsed = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - state.startedAt

                    if elapsed >= launch.maximumSessionMilliseconds then
                        terminate (Some "session lifetime limit reached")

                    let ownedRunning =
                        if OperatingSystem.IsLinux() || OperatingSystem.IsAndroid() then
                            rootExitCode.IsNone || not (List.isEmpty (ownedDescendants command.Id))
                        else
                            not command.HasExited

                    if rootExitCode.IsSome && not ownedRunning then
                        let mutable captureClosed = false

                        try
                            do! pumps.WaitAsync(TimeSpan.FromSeconds 1.0)
                            captureClosed <- true
                        with :? TimeoutException ->
                            markCaptureLoss "output pipes remained open after the owned process set stopped"

                            try
                                command.StandardOutput.BaseStream.Dispose()
                                command.StandardError.BaseStream.Dispose()
                            with _ ->
                                ()

                        let finalStatus =
                            if captureClosed then
                                if terminationRequested then "terminated" else "exited"
                            else
                                "lost"

                        update (fun current ->
                            { current with
                                status = finalStatus
                                exitCode = rootExitCode
                                ownershipComplete = captureClosed
                                reason =
                                    if captureClosed then
                                        terminationReason
                                    else
                                        Some "detected output owner outside the controlled process set" })

                        finished <- true
                    else
                        if terminationRequested && ownedRunning then
                            let terminationAge =
                                terminationRequestedAt
                                |> Option.map (fun requested -> DateTimeOffset.UtcNow - requested)
                                |> Option.defaultValue TimeSpan.Zero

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
                                        reason = Some "termination could not be confirmed" })

                                finished <- true

                        if not finished then
                            do! Task.Delay 20

                return 0
            with failure ->
                try
                    terminate (Some "worker failed")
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
                        status = "lost"
                        ownershipComplete = false
                        reason = Some("shell worker failed: " + failure.Message) })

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
