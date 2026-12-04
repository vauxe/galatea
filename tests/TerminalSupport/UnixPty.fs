module internal Galatea.Tests.UnixPty

open System
open System.Collections
open System.IO
open System.Reflection
open System.Runtime.InteropServices
open Galatea.Terminal

let testCommand arguments =
    let executable =
        Environment.ProcessPath |> Option.ofObj |> Option.defaultValue "dotnet"

    [
        executable
        if String.Equals(Path.GetFileNameWithoutExtension executable, "dotnet", StringComparison.OrdinalIgnoreCase) then
            Assembly.GetExecutingAssembly().Location
        yield! arguments
    ]

let environment () =
    Environment.GetEnvironmentVariables()
    |> Seq.cast<DictionaryEntry>
    |> Seq.map (fun entry -> string entry.Key, string entry.Value)
    |> Map.ofSeq

type CStringVector(values: string list) =
    let strings = values |> List.map Marshal.StringToCoTaskMemUTF8
    let vector = Marshal.AllocHGlobal((strings.Length + 1) * IntPtr.Size)

    do
        strings
        |> List.iteri (fun index value -> Marshal.WriteIntPtr(vector, index * IntPtr.Size, value))

        Marshal.WriteIntPtr(vector, strings.Length * IntPtr.Size, IntPtr.Zero)

    member _.Pointer = vector
    member _.First = strings.Head

    interface IDisposable with
        member _.Dispose() =
            strings |> List.iter Marshal.FreeCoTaskMem
            Marshal.FreeHGlobal vector

[<DllImport("libc", EntryPoint = "openpty", SetLastError = true)>]
extern int private libcOpenpty(int& master, int& slave, nativeint name, nativeint termios, nativeint size)

[<DllImport("libutil.so.1", EntryPoint = "openpty", SetLastError = true)>]
extern int private libutilOpenpty(int& master, int& slave, nativeint name, nativeint termios, nativeint size)

let setPairCloseOnExec first second =
    if Libc.fcntl (first, 2, 1) < 0 || Libc.fcntl (second, 2, 1) < 0 then
        let error = Marshal.GetLastPInvokeError()
        Libc.close first |> ignore
        Libc.close second |> ignore
        failwithf "fcntl(F_SETFD, FD_CLOEXEC) failed (errno %d)" error

let openPty () =
    let mutable master = -1
    let mutable slave = -1

    let result =
        try
            libcOpenpty (&master, &slave, 0n, 0n, 0n)
        with :? EntryPointNotFoundException when OperatingSystem.IsLinux() ->
            libutilOpenpty (&master, &slave, 0n, 0n, 0n)

    if result <> 0 then
        failwithf "openpty failed (errno %d)" (Marshal.GetLastPInvokeError())

    setPairCloseOnExec master slave
    master, slave

let rec retryInterrupted operation =
    let result = operation ()

    if result = -1n && Marshal.GetLastPInvokeError() = 4 then
        retryInterrupted operation
    else
        result

[<DllImport("libc", EntryPoint = "fcntl", SetLastError = true)>]
extern int private fcntlGet(int fd, int command)

let private descriptorFlags fd = fcntlGet (fd, 1) // F_GETFD

[<DllImport("libc", SetLastError = true)>]
extern int posix_spawn_file_actions_init(nativeint actions)

[<DllImport("libc", SetLastError = true)>]
extern int posix_spawn_file_actions_adddup2(nativeint actions, int source, int target)

[<DllImport("libc", SetLastError = true)>]
extern int posix_spawn_file_actions_addclose(nativeint actions, int fd)

[<DllImport("libc")>]
extern int private posix_spawn_file_actions_addclosefrom_np(nativeint actions, int fd)

[<DllImport("libc")>]
extern int private posix_spawn_file_actions_addinherit_np(nativeint actions, int fd)

[<DllImport("libc", SetLastError = true)>]
extern int posix_spawn_file_actions_addchdir_np(nativeint actions, [<MarshalAs(UnmanagedType.LPUTF8Str)>] string path)

[<DllImport("libc", SetLastError = true)>]
extern int posix_spawn_file_actions_destroy(nativeint actions)

[<DllImport("libc")>]
extern int private posix_spawnattr_init(nativeint attributes)

[<DllImport("libc")>]
extern int private posix_spawnattr_setflags(nativeint attributes, int16 flags)

[<DllImport("libc")>]
extern int private posix_spawnattr_destroy(nativeint attributes)

[<DllImport("libc", SetLastError = true)>]
extern int posix_spawnp(
    int& pid,
    nativeint executable,
    nativeint actions,
    nativeint attributes,
    nativeint argv,
    nativeint environment
)

[<DllImport("libc", SetLastError = true)>]
extern int kill(int pid, int signal)

[<DllImport("libc", SetLastError = true)>]
extern int waitpid(int pid, int& status, int options)

let private checkSpawn name error =
    if error <> 0 then
        failwithf "%s failed (errno %d)" name error

let private closeUnrelated actions master slave targets =
    let addClose fd =
        checkSpawn "addclose" (posix_spawn_file_actions_addclose (actions, fd))

    if OperatingSystem.IsMacOS() then
        // CLOEXEC_DEFAULT keeps only dup2 targets and explicitly inherited descriptors.
        for fd in [ 0..2 ] do
            if not (List.contains fd targets) && fd <> master && fd <> slave then
                let flags = descriptorFlags fd

                if flags >= 0 && flags &&& 1 = 0 then
                    checkSpawn "addinherit" (posix_spawn_file_actions_addinherit_np (actions, fd))
    else
        for fd in [ master; slave ] do
            if fd < 3 && not (List.contains fd targets) then
                addClose fd

        try
            checkSpawn "addclosefrom" (posix_spawn_file_actions_addclosefrom_np (actions, 3))
        with :? EntryPointNotFoundException when OperatingSystem.IsLinux() ->
            // Older glibc lacks closefrom. Snapshot inheritable descriptors before spawning.
            for path in Directory.GetFileSystemEntries("/proc/self/fd") do
                let fd = Int32.Parse(Path.GetFileName(path.AsSpan()))
                let flags = descriptorFlags fd

                if fd >= 3 && (fd = master || fd = slave || (flags >= 0 && flags &&& 1 = 0)) then
                    addClose fd

let private withSpawnState name init destroy run =
    let state = Marshal.AllocHGlobal 1024

    try
        checkSpawn name (init state)

        try
            run state
        finally
            destroy state |> ignore
    finally
        Marshal.FreeHGlobal state

let spawn master slave targets directory (newSession: bool) command variables =
    withSpawnState "posix_spawnattr_init" posix_spawnattr_init posix_spawnattr_destroy (fun attributes ->
        let flags =
            if OperatingSystem.IsMacOS() then
                0x4000s ||| (if newSession then 0x0400s else 0s)
            elif newSession then
                0x80s
            else
                0s

        checkSpawn "posix_spawnattr_setflags" (posix_spawnattr_setflags (attributes, flags))

        withSpawnState
            "posix_spawn_file_actions_init"
            posix_spawn_file_actions_init
            posix_spawn_file_actions_destroy
            (fun actions ->
                for target in targets do
                    checkSpawn "adddup2" (posix_spawn_file_actions_adddup2 (actions, slave, target))

                closeUnrelated actions master slave targets

                directory
                |> Option.iter (fun path ->
                    checkSpawn "addchdir" (posix_spawn_file_actions_addchdir_np (actions, path)))

                use argv = new CStringVector(command)

                use envp =
                    new CStringVector(variables |> Map.toList |> List.map (fun (key, value) -> key + "=" + value))

                let mutable pid = 0

                checkSpawn
                    "posix_spawnp"
                    (posix_spawnp (&pid, argv.First, actions, attributes, argv.Pointer, envp.Pointer))

                pid))
