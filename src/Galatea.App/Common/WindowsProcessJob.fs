namespace Galatea.App.Common

open System
open System.ComponentModel
open System.Runtime.InteropServices
open Microsoft.Win32.SafeHandles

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

module internal WindowsProcessJob =
    module private Native =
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


    let private require success =
        if not success then
            raise (Win32Exception(Marshal.GetLastPInvokeError()))

    // The returned handle is owned by the caller. Its last close terminates the whole job.
    let create () =
        let handle = Native.CreateJobObject(0n, 0n)

        if handle = 0n then
            raise (Win32Exception(Marshal.GetLastPInvokeError()))

        try
            let mutable limits = Unchecked.defaultof<CommandJobExtendedLimitInformation>
            limits.BasicLimitInformation.LimitFlags <- 0x00002000u

            require (
                Native.SetInformationJobObject(
                    handle,
                    9,
                    &limits,
                    uint32 (Marshal.SizeOf<CommandJobExtendedLimitInformation>())
                )
            )

            handle
        with _ ->
            use owned = new SafeFileHandle(handle, true)
            reraise ()

    let assign job child =
        require (Native.AssignProcessToJobObject(job, child))
