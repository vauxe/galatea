namespace Galatea.App.Common

open System
open System.Diagnostics
open System.Globalization
open System.IO
open System.Runtime.InteropServices
open Microsoft.Win32.SafeHandles

/// Only a dedicated command helper may enable this process-wide ownership policy.
/// The helper owns every direct child and adopts orphaned descendants.
module internal LinuxChildProcesses =
    [<Struct; StructLayout(LayoutKind.Sequential)>]
    type private PollDescriptor =
        val mutable descriptor: int
        val mutable events: int16
        val mutable returned: int16

    module private Native =
        [<DllImport("libc", EntryPoint = "syscall", SetLastError = true)>]
        extern nativeint openProcess(nativeint number, int pid, uint32 flags)

        [<DllImport("libc", EntryPoint = "syscall", SetLastError = true)>]
        extern nativeint signalProcess(nativeint number, int descriptor, int signal, nativeint info, uint32 flags)

        [<DllImport("libc", EntryPoint = "prctl", SetLastError = true)>]
        extern int configure(int option, unativeint a, unativeint b, unativeint c, unativeint d)

        [<DllImport("libc", EntryPoint = "setsid", SetLastError = true)>]
        extern int createSession()

        [<DllImport("libc", EntryPoint = "getsid", SetLastError = true)>]
        extern int session(int pid)

        [<DllImport("libc", EntryPoint = "sigaction", SetLastError = true)>]
        extern int setSignal(int signal, [<In>] byte[] action, [<Out>] byte[] previous)

        [<DllImport("libc", EntryPoint = "poll", SetLastError = true)>]
        extern int poll([<In; Out>] PollDescriptor[] descriptors, unativeint count, int timeout)

        [<DllImport("libc", EntryPoint = "waitid", SetLastError = true)>]
        extern int wait(int kind, int descriptor, byte[] info, int options)

    let private failure operation =
        IOException(sprintf "%s: errno %d" operation (Marshal.GetLastPInvokeError()))

    let private openProcess pid =
        let descriptor = int (Native.openProcess (434n, pid, 0u))

        if descriptor >= 0 then
            Some(new SafeFileHandle(nativeint descriptor, true))
        elif Marshal.GetLastPInvokeError() = 3 then
            None // The child has already been reaped.
        else
            raise (failure "Cannot open an owned process handle")

    let private signal descriptor value =
        if
            Native.signalProcess (424n, descriptor, value, 0n, 0u) < 0n
            && Marshal.GetLastPInvokeError() <> 3
        then
            raise (failure "Cannot signal an owned process")

    /// Capture a directly started child's identity before authorizing its work.
    let capture (child: Process) =
        match RuntimeInformation.ProcessArchitecture with
        | Architecture.X64
        | Architecture.Arm64 -> ()
        | _ -> raise (PlatformNotSupportedException "Owned processes require Linux x64 or arm64 with pidfd support.")

        let handle = openProcess child.Id

        if child.HasExited then
            handle |> Option.iter _.Dispose()
            None
        else
            handle

    let terminate (handle: SafeFileHandle) =
        signal (int (handle.DangerousGetHandle())) 9

    let enable () =
        match RuntimeInformation.ProcessArchitecture with
        | Architecture.X64
        | Architecture.Arm64 -> ()
        | _ -> raise (PlatformNotSupportedException "Owned processes require Linux x64 or arm64 with pidfd support.")

        let procIdentity = File.ReadAllText("/proc/self/stat").Split(' ', 2)[0]

        if
            Int32.Parse(procIdentity, NumberStyles.None, CultureInfo.InvariantCulture)
            <> Environment.ProcessId
        then
            raise (PlatformNotSupportedException "Process ownership requires procfs in the helper's PID namespace.")

        File.ReadAllText(sprintf "/proc/self/task/%d/children" Environment.ProcessId)
        |> ignore

        // Probe before launching anything. P_PIDFD waiting requires Linux 5.4.
        use current = openProcess Environment.ProcessId |> Option.get
        let descriptor = int (current.DangerousGetHandle())
        signal descriptor 0
        let info = Array.zeroCreate<byte> 128

        if
            Native.wait (3, descriptor, info, 5) <> -1
            || Marshal.GetLastPInvokeError() <> 10
        then
            raise (failure "Owned processes require pidfd waiting support")

        // Terminal group signals must not kill the owner before it cleans children.
        if Native.session (0) <> Environment.ProcessId && Native.createSession () < 0 then
            raise (failure "Cannot isolate the process owner from terminal signals")

        if Native.configure (36, 1un, 0un, 0un, 0un) <> 0 then
            raise (failure "Cannot establish descendant ownership")

    // The dedicated helper has no concurrent writers during command startup.
    // Children must not inherit the managed runtime's ignored SIGPIPE disposition.
    let startCommand (child: Process) =
        // Opaque excess storage for the supported 64-bit Linux sigaction layouts.
        // Zero specifies SIG_DFL, an empty mask and no flags; preserve the old action exactly.
        let defaults = Array.zeroCreate<byte> 256
        let previous = Array.zeroCreate<byte> 256

        if Native.setSignal (13, defaults, previous) <> 0 then
            raise (failure "Cannot restore command pipe signal")

        try
            child.Start()
        finally
            if Native.setSignal (13, previous, defaults) <> 0 then
                raise (failure "Cannot restore process-owner pipe signal")

    let private children () =
        Directory.EnumerateDirectories "/proc/self/task"
        |> Seq.collect (fun directory ->
            try
                File.ReadAllText(Path.Combine(directory, "children")).Split(' ', StringSplitOptions.RemoveEmptyEntries)
                |> Seq.choose (fun value ->
                    match Int32.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture) with
                    | true, pid when pid > 0 -> Some pid
                    | _ -> None)
            with
            | :? FileNotFoundException
            | :? DirectoryNotFoundException -> Seq.empty)
        |> Seq.distinct
        |> List.ofSeq

    let private stillOwned pid =
        try
            let stat = File.ReadAllText(sprintf "/proc/%d/stat" pid)
            let ending = stat.LastIndexOf(')')

            if ending < 0 || ending + 2 >= stat.Length then
                raise (InvalidDataException "Cannot inspect owned process identity.")

            let fields =
                stat.Substring(ending + 2).Split(' ', StringSplitOptions.RemoveEmptyEntries)

            fields.Length > 1
            && Int32.Parse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture) = Environment.ProcessId
        with
        | :? FileNotFoundException
        | :? DirectoryNotFoundException -> false

    let private withChild pid action =
        match openProcess pid with
        | None -> None
        | Some handle ->
            use owned = handle
            // Open the stable handle first, then verify ownership. PID reuse can
            // only make this check fail or leave an already exited handle.
            if stillOwned pid then
                Some(action (int (owned.DangerousGetHandle())))
            else
                None

    let signalAll value =
        for pid in children () do
            withChild pid (fun descriptor -> signal descriptor value) |> ignore

    let private hasChildrenExcept excluded =
        let live =
            children ()
            |> List.filter (fun pid -> Some pid <> excluded)
            |> List.fold
                (fun live pid ->
                    let running =
                        withChild pid (fun descriptor ->
                            let descriptors = [| PollDescriptor(descriptor = descriptor, events = 1s) |]
                            let ready = Native.poll (descriptors, 1un, 0)

                            if ready < 0 && Marshal.GetLastPInvokeError() <> 4 then
                                raise (failure "Cannot inspect an owned process handle")

                            if ready <= 0 then
                                true
                            else
                                let info = Array.zeroCreate<byte> 128
                                // Reap this exact adopted child; never wait on a reusable PID.
                                if
                                    Native.wait (3, descriptor, info, 5) < 0 && Marshal.GetLastPInvokeError() <> 10
                                then
                                    raise (failure "Cannot reap an owned process")

                                false)
                        |> Option.defaultValue false

                    live || running)
                false

        // A child can exit during the scan and transfer another generation to us.
        // Only an empty fresh child list establishes that cleanup is complete.
        live || (children () |> List.exists (fun pid -> Some pid <> excluded))

    let hasDescendants (root: Process) =
        // Process owns the root's exit status. Reuse of an exited root PID cannot hide a new child.
        hasChildrenExcept (if root.HasExited then None else Some root.Id)

    let hasChildren () = hasChildrenExcept None
