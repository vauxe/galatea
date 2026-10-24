namespace Galatea.Terminal

open System
open System.ComponentModel
open System.IO
open System.IO.Pipes
open System.Runtime.InteropServices
open System.Threading
open System.Threading.Tasks
open Microsoft.Win32.SafeHandles

[<Struct; StructLayout(LayoutKind.Sequential)>]
type private CommandSecurityAttributes =
    val mutable Length: uint32
    val mutable SecurityDescriptor: nativeint
    val mutable InheritHandle: bool

[<Struct; StructLayout(LayoutKind.Sequential)>]
type private CommandStartupInfo =
    val mutable Size: uint32
    val mutable Reserved: nativeint
    val mutable Desktop: nativeint
    val mutable Title: nativeint
    val mutable X: uint32
    val mutable Y: uint32
    val mutable XSize: uint32
    val mutable YSize: uint32
    val mutable XCountChars: uint32
    val mutable YCountChars: uint32
    val mutable FillAttribute: uint32
    val mutable Flags: uint32
    val mutable ShowWindow: uint16
    val mutable Reserved2Size: uint16
    val mutable Reserved2: nativeint
    val mutable StandardInput: nativeint
    val mutable StandardOutput: nativeint
    val mutable StandardError: nativeint

[<Struct; StructLayout(LayoutKind.Sequential)>]
type private CommandStartupInfoEx =
    val mutable StartupInfo: CommandStartupInfo
    val mutable AttributeList: nativeint

[<Struct; StructLayout(LayoutKind.Sequential)>]
type private CommandProcessInformation =
    val mutable Process: nativeint
    val mutable Thread: nativeint
    val mutable ProcessId: uint32
    val mutable ThreadId: uint32

[<Struct; StructLayout(LayoutKind.Sequential)>]
type private CommandJobBasicLimitInformation =
    val mutable PerProcessUserTimeLimit: int64
    val mutable PerJobUserTimeLimit: int64
    val mutable LimitFlags: uint32
    val mutable MinimumWorkingSetSize: unativeint
    val mutable MaximumWorkingSetSize: unativeint
    val mutable ActiveProcessLimit: uint32
    val mutable Affinity: unativeint
    val mutable PriorityClass: uint32
    val mutable SchedulingClass: uint32

[<Struct; StructLayout(LayoutKind.Sequential)>]
type private CommandJobIoCounters =
    val mutable ReadOperationCount: uint64
    val mutable WriteOperationCount: uint64
    val mutable OtherOperationCount: uint64
    val mutable ReadTransferCount: uint64
    val mutable WriteTransferCount: uint64
    val mutable OtherTransferCount: uint64

[<Struct; StructLayout(LayoutKind.Sequential)>]
type private CommandJobExtendedLimitInformation =
    val mutable BasicLimitInformation: CommandJobBasicLimitInformation
    val mutable IoInfo: CommandJobIoCounters
    val mutable ProcessMemoryLimit: unativeint
    val mutable JobMemoryLimit: unativeint
    val mutable PeakProcessMemoryUsed: unativeint
    val mutable PeakJobMemoryUsed: unativeint

module private WindowsCommandNative =
    [<Literal>]
    let GenericRead = 0x80000000u

    [<Literal>]
    let GenericWrite = 0x40000000u

    [<Literal>]
    let FileShareReadWrite = 3u

    [<Literal>]
    let OpenExisting = 3u

    [<Literal>]
    let FileAttributeNormal = 0x00000080u

    [<Literal>]
    let StartfUseStdHandles = 0x00000100u

    [<Literal>]
    let CreateSuspended = 0x00000004u

    [<Literal>]
    let DetachedProcess = 0x00000008u

    [<Literal>]
    let ExtendedStartupInfoPresent = 0x00080000u

    [<Literal>]
    let ProcThreadAttributeHandleList = 0x00020002

    [<Literal>]
    let JobObjectExtendedLimitInformation = 9

    [<Literal>]
    let JobObjectLimitKillOnJobClose = 0x00002000u

    [<Literal>]
    let Infinite = 0xFFFFFFFFu

    [<DllImport("kernel32.dll",
                EntryPoint = "CreateFileW",
                CharSet = CharSet.Unicode,
                SetLastError = true,
                ExactSpelling = true)>]
    extern nativeint CreateFile(
        string fileName,
        uint32 desiredAccess,
        uint32 shareMode,
        CommandSecurityAttributes& security,
        uint32 creationDisposition,
        uint32 flags,
        nativeint template
    )

    [<DllImport("kernel32.dll",
                EntryPoint = "CreateJobObjectW",
                CharSet = CharSet.Unicode,
                SetLastError = true,
                ExactSpelling = true)>]
    extern nativeint CreateJobObject(nativeint attributes, nativeint name)

    [<DllImport("kernel32.dll", SetLastError = true)>]
    extern bool SetInformationJobObject(
        nativeint job,
        int informationClass,
        CommandJobExtendedLimitInformation& information,
        uint32 informationLength
    )

    [<DllImport("kernel32.dll", SetLastError = true)>]
    extern bool AssignProcessToJobObject(nativeint job, nativeint childProcess)

    [<DllImport("kernel32.dll", SetLastError = true)>]
    extern bool TerminateJobObject(SafeFileHandle job, uint32 exitCode)

    [<DllImport("kernel32.dll", EntryPoint = "TerminateJobObject", SetLastError = true, ExactSpelling = true)>]
    extern bool TerminateJobObjectRaw(nativeint job, uint32 exitCode)

    [<DllImport("kernel32.dll", SetLastError = true)>]
    extern bool TerminateProcess(nativeint childProcess, uint32 exitCode)

    [<DllImport("kernel32.dll", SetLastError = true)>]
    extern uint32 ResumeThread(nativeint thread)

    [<DllImport("kernel32.dll", SetLastError = true)>]
    extern uint32 WaitForSingleObject(SafeFileHandle childProcess, uint32 milliseconds)

    [<DllImport("kernel32.dll", SetLastError = true)>]
    extern bool GetExitCodeProcess(SafeFileHandle childProcess, uint32& exitCode)

    [<DllImport("kernel32.dll", SetLastError = true)>]
    extern bool CloseHandle(nativeint handle)

    [<DllImport("kernel32.dll", SetLastError = true)>]
    extern bool InitializeProcThreadAttributeList(
        nativeint attributeList,
        uint32 attributeCount,
        uint32 flags,
        nativeint& size
    )

    [<DllImport("kernel32.dll", SetLastError = true)>]
    extern bool UpdateProcThreadAttribute(
        nativeint attributeList,
        uint32 flags,
        nativeint attribute,
        nativeint value,
        unativeint size,
        nativeint previousValue,
        nativeint returnSize
    )

    [<DllImport("kernel32.dll")>]
    extern void DeleteProcThreadAttributeList(nativeint attributeList)

    [<DllImport("kernel32.dll",
                EntryPoint = "CreateProcessW",
                CharSet = CharSet.Unicode,
                SetLastError = true,
                ExactSpelling = true)>]
    extern bool CreateProcess(
        string applicationName,
        nativeint commandLine,
        nativeint processAttributes,
        nativeint threadAttributes,
        bool inheritHandles,
        uint32 creationFlags,
        nativeint environment,
        string currentDirectory,
        CommandStartupInfoEx& startupInfo,
        CommandProcessInformation& processInformation
    )

    let lastError () =
        Win32Exception(Marshal.GetLastWin32Error())

    let require (succeeded: bool) =
        if not succeeded then
            raise (lastError ())

    let closeHandle (handle: nativeint) =
        if handle <> 0n && handle <> nativeint -1 then
            CloseHandle(handle) |> ignore

[<Sealed>]
type WindowsCommandProcess
    private
    (
        standardOutput: NamedPipeServerStream,
        standardError: NamedPipeServerStream,
        childProcess: SafeFileHandle,
        job: SafeFileHandle
    ) =
    let mutable stopped = 0
    let jobGate = obj ()

    let terminateJob () =
        lock jobGate (fun () ->
            if not job.IsClosed && not job.IsInvalid then
                WindowsCommandNative.TerminateJobObject(job, 1u) |> ignore)

    let disposeJob () = lock jobGate (fun () -> job.Dispose())

    let exitTask =
        Task.Factory.StartNew<int>(
            (fun () ->
                try
                    let waitResult =
                        WindowsCommandNative.WaitForSingleObject(childProcess, WindowsCommandNative.Infinite)

                    if waitResult <> 0u then
                        raise (WindowsCommandNative.lastError ())

                    let mutable exitCode = 0u
                    WindowsCommandNative.require (WindowsCommandNative.GetExitCodeProcess(childProcess, &exitCode))
                    int exitCode
                finally
                    terminateJob ()
                    disposeJob ()
                    childProcess.Dispose()),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default
        )

    interface ICommandProcess with
        member _.StandardOutput = standardOutput :> Stream
        member _.StandardError = standardError :> Stream

        member _.WaitForExitAsync(cancellation) =
            if cancellation.CanBeCanceled then
                exitTask.WaitAsync(cancellation)
            else
                exitTask

        member _.Stop() =
            if Interlocked.Exchange(&stopped, 1) = 0 then
                terminateJob ()
                disposeJob ()

    interface IDisposable with
        member this.Dispose() =
            (this :> ICommandProcess).Stop()
            standardOutput.Dispose()
            standardError.Dispose()

    static member private QuoteExecutable(path: string) =
        let trimmed = path.TrimEnd([| '\\' |])
        let trailingSeparators = path.Length - trimmed.Length
        "\"" + trimmed + String('\\', trailingSeparators * 2) + "\""

    static member Start(command: string, directory: string) : ICommandProcess =
        if not (OperatingSystem.IsWindows()) then
            raise (PlatformNotSupportedException("Windows command processes are available only on Windows."))

        if String.IsNullOrWhiteSpace(command) || command.Contains '\u0000' then
            invalidArg (nameof command) "Provide a non-empty command without NUL characters."

        if
            String.IsNullOrWhiteSpace(directory)
            || directory.Contains '\u0000'
            || not (Path.IsPathFullyQualified(directory))
        then
            invalidArg (nameof directory) "Choose an absolute local directory."

        if not (Directory.Exists(directory)) then
            raise (DirectoryNotFoundException("The command working directory does not exist: " + directory))

        let commandProcessor =
            match Option.ofObj (Environment.GetEnvironmentVariable("COMSPEC")) with
            | Some configured when not (String.IsNullOrWhiteSpace(configured)) -> configured
            | _ ->
                let systemDirectory = Environment.SystemDirectory

                if String.IsNullOrWhiteSpace(systemDirectory) then
                    "cmd.exe"
                else
                    Path.Combine(systemDirectory, "cmd.exe")

        let commandLine =
            WindowsCommandProcess.QuoteExecutable(commandProcessor) + " /d /c " + command

        let pipeOptions = PipeOptions.Asynchronous ||| PipeOptions.CurrentUserOnly
        let standardOutputName = "galatea-" + Guid.NewGuid().ToString("N")
        let standardErrorName = "galatea-" + Guid.NewGuid().ToString("N")
        let mutable standardOutputPipe: NamedPipeServerStream option = None
        let mutable standardErrorPipe: NamedPipeServerStream option = None
        let mutable standardOutputConnection: Task option = None
        let mutable standardErrorConnection: Task option = None
        let mutable standardOutputWrite = 0n
        let mutable standardErrorWrite = 0n
        let mutable standardInput = 0n
        let mutable jobHandle = 0n
        let mutable processHandle = 0n
        let mutable threadHandle = 0n
        let mutable attributeList = 0n
        let mutable attributeListInitialized = false
        let mutable handlesPointer = 0n
        let mutable commandPointer = 0n
        let mutable ownsHandles = false

        try
            let outputServer =
                new NamedPipeServerStream(
                    standardOutputName,
                    PipeDirection.In,
                    1,
                    PipeTransmissionMode.Byte,
                    pipeOptions,
                    4096,
                    4096
                )

            standardOutputPipe <- Some outputServer
            standardOutputConnection <- Some(outputServer.WaitForConnectionAsync())

            let errorServer =
                new NamedPipeServerStream(
                    standardErrorName,
                    PipeDirection.In,
                    1,
                    PipeTransmissionMode.Byte,
                    pipeOptions,
                    4096,
                    4096
                )

            standardErrorPipe <- Some errorServer
            standardErrorConnection <- Some(errorServer.WaitForConnectionAsync())

            let mutable securityAttributes = Unchecked.defaultof<CommandSecurityAttributes>
            securityAttributes.Length <- uint32 (Marshal.SizeOf<CommandSecurityAttributes>())
            securityAttributes.InheritHandle <- true

            standardOutputWrite <-
                WindowsCommandNative.CreateFile(
                    "\\\\.\\pipe\\" + standardOutputName,
                    WindowsCommandNative.GenericWrite,
                    0u,
                    &securityAttributes,
                    WindowsCommandNative.OpenExisting,
                    WindowsCommandNative.FileAttributeNormal,
                    0n
                )

            if standardOutputWrite = 0n || standardOutputWrite = nativeint -1 then
                raise (WindowsCommandNative.lastError ())

            standardErrorWrite <-
                WindowsCommandNative.CreateFile(
                    "\\\\.\\pipe\\" + standardErrorName,
                    WindowsCommandNative.GenericWrite,
                    0u,
                    &securityAttributes,
                    WindowsCommandNative.OpenExisting,
                    WindowsCommandNative.FileAttributeNormal,
                    0n
                )

            if standardErrorWrite = 0n || standardErrorWrite = nativeint -1 then
                raise (WindowsCommandNative.lastError ())

            standardOutputConnection.Value.GetAwaiter().GetResult()
            standardErrorConnection.Value.GetAwaiter().GetResult()

            standardInput <-
                WindowsCommandNative.CreateFile(
                    "NUL",
                    WindowsCommandNative.GenericRead,
                    WindowsCommandNative.FileShareReadWrite,
                    &securityAttributes,
                    WindowsCommandNative.OpenExisting,
                    WindowsCommandNative.FileAttributeNormal,
                    0n
                )

            if standardInput = 0n || standardInput = nativeint -1 then
                raise (WindowsCommandNative.lastError ())

            jobHandle <- WindowsCommandNative.CreateJobObject(0n, 0n)

            if jobHandle = 0n then
                raise (WindowsCommandNative.lastError ())

            let mutable jobLimits = Unchecked.defaultof<CommandJobExtendedLimitInformation>
            jobLimits.BasicLimitInformation.LimitFlags <- WindowsCommandNative.JobObjectLimitKillOnJobClose

            WindowsCommandNative.require (
                WindowsCommandNative.SetInformationJobObject(
                    jobHandle,
                    WindowsCommandNative.JobObjectExtendedLimitInformation,
                    &jobLimits,
                    uint32 (Marshal.SizeOf<CommandJobExtendedLimitInformation>())
                )
            )

            let mutable attributeSize = 0n

            WindowsCommandNative.InitializeProcThreadAttributeList(0n, 1u, 0u, &attributeSize)
            |> ignore

            let size = int attributeSize

            if size <= 0 then
                raise (WindowsCommandNative.lastError ())

            attributeList <- Marshal.AllocHGlobal(size)

            WindowsCommandNative.require (
                WindowsCommandNative.InitializeProcThreadAttributeList(attributeList, 1u, 0u, &attributeSize)
            )

            attributeListInitialized <- true
            handlesPointer <- Marshal.AllocHGlobal(3 * IntPtr.Size)
            Marshal.WriteIntPtr(handlesPointer, 0, standardInput)
            Marshal.WriteIntPtr(handlesPointer, IntPtr.Size, standardOutputWrite)
            Marshal.WriteIntPtr(handlesPointer, 2 * IntPtr.Size, standardErrorWrite)

            WindowsCommandNative.require (
                WindowsCommandNative.UpdateProcThreadAttribute(
                    attributeList,
                    0u,
                    nativeint WindowsCommandNative.ProcThreadAttributeHandleList,
                    handlesPointer,
                    unativeint (3 * IntPtr.Size),
                    0n,
                    0n
                )
            )

            let mutable startup = Unchecked.defaultof<CommandStartupInfoEx>
            startup.StartupInfo.Size <- uint32 (Marshal.SizeOf<CommandStartupInfoEx>())
            startup.StartupInfo.Flags <- WindowsCommandNative.StartfUseStdHandles
            startup.StartupInfo.StandardInput <- standardInput
            startup.StartupInfo.StandardOutput <- standardOutputWrite
            startup.StartupInfo.StandardError <- standardErrorWrite
            startup.AttributeList <- attributeList
            let mutable processInfo = Unchecked.defaultof<CommandProcessInformation>
            commandPointer <- Marshal.StringToHGlobalUni(commandLine)

            WindowsCommandNative.require (
                WindowsCommandNative.CreateProcess(
                    commandProcessor,
                    commandPointer,
                    0n,
                    0n,
                    true,
                    WindowsCommandNative.CreateSuspended
                    ||| WindowsCommandNative.DetachedProcess
                    ||| WindowsCommandNative.ExtendedStartupInfoPresent,
                    0n,
                    directory,
                    &startup,
                    &processInfo
                )
            )

            WindowsCommandNative.closeHandle standardOutputWrite
            standardOutputWrite <- 0n
            WindowsCommandNative.closeHandle standardErrorWrite
            standardErrorWrite <- 0n
            WindowsCommandNative.closeHandle standardInput
            standardInput <- 0n
            processHandle <- processInfo.Process
            threadHandle <- processInfo.Thread

            WindowsCommandNative.require (WindowsCommandNative.AssignProcessToJobObject(jobHandle, processHandle))

            if WindowsCommandNative.ResumeThread(threadHandle) = WindowsCommandNative.Infinite then
                raise (WindowsCommandNative.lastError ())

            WindowsCommandNative.closeHandle threadHandle
            threadHandle <- 0n

            let outputServer = standardOutputPipe.Value
            let errorServer = standardErrorPipe.Value
            let processSafeHandle = new SafeFileHandle(processHandle, true)
            let jobSafeHandle = new SafeFileHandle(jobHandle, true)
            processHandle <- 0n
            jobHandle <- 0n
            standardOutputPipe <- None
            standardErrorPipe <- None
            ownsHandles <- true

            new WindowsCommandProcess(outputServer, errorServer, processSafeHandle, jobSafeHandle) :> ICommandProcess
        finally
            if attributeListInitialized then
                WindowsCommandNative.DeleteProcThreadAttributeList(attributeList)

            if attributeList <> 0n then
                Marshal.FreeHGlobal(attributeList)

            if handlesPointer <> 0n then
                Marshal.FreeHGlobal(handlesPointer)

            if commandPointer <> 0n then
                Marshal.FreeHGlobal(commandPointer)

            if not ownsHandles then
                if jobHandle <> 0n then
                    WindowsCommandNative.TerminateJobObjectRaw(jobHandle, 1u) |> ignore

                if processHandle <> 0n then
                    WindowsCommandNative.TerminateProcess(processHandle, 1u) |> ignore

                WindowsCommandNative.closeHandle threadHandle
                WindowsCommandNative.closeHandle processHandle
                WindowsCommandNative.closeHandle jobHandle
                WindowsCommandNative.closeHandle standardOutputWrite
                WindowsCommandNative.closeHandle standardErrorWrite
                WindowsCommandNative.closeHandle standardInput

                standardOutputPipe |> Option.iter (fun pipe -> pipe.Dispose())
                standardErrorPipe |> Option.iter (fun pipe -> pipe.Dispose())

                standardOutputConnection
                |> Option.iter (fun connection ->
                    try
                        connection.GetAwaiter().GetResult()
                    with _ ->
                        ())

                standardErrorConnection
                |> Option.iter (fun connection ->
                    try
                        connection.GetAwaiter().GetResult()
                    with _ ->
                        ())
