namespace Galatea.Terminal

open System
open System.Runtime.InteropServices

[<Struct; StructLayout(LayoutKind.Sequential)>]
type internal WindowSize =
    val mutable Rows: uint16
    val mutable Columns: uint16
    val mutable PixelWidth: uint16
    val mutable PixelHeight: uint16

[<Struct; StructLayout(LayoutKind.Sequential)>]
type internal PollDescriptor =
    val mutable Descriptor: int
    val mutable Events: int16
    val mutable Returned: int16

module internal Libc =
    let private appleArm64 =
        OperatingSystem.IsMacOS()
        && RuntimeInformation.ProcessArchitecture = Architecture.Arm64

    [<DllImport("libc", SetLastError = true)>]
    extern int tcgetattr(int descriptor, byte[] settings)

    [<DllImport("libc", SetLastError = true)>]
    extern int tcsetattr(int descriptor, int action, byte[] settings)

    [<DllImport("libc")>]
    extern void cfmakeraw(byte[] settings)

    [<DllImport("libc", EntryPoint = "ioctl", SetLastError = true)>]
    extern int private ioctlFixed(int descriptor, unativeint request, WindowSize& size)

    // Apple ARM64 puts variadic arguments in 8-byte stack slots. Fill x2–x7
    // so a fixed-signature P/Invoke places the argument at [sp+0].
    [<DllImport("libc", EntryPoint = "ioctl", SetLastError = true)>]
    extern int private ioctlAppleArm64(
        int descriptor,
        unativeint request,
        nativeint x2,
        nativeint x3,
        nativeint x4,
        nativeint x5,
        nativeint x6,
        nativeint x7,
        WindowSize& size
    )

    let ioctl (descriptor, request, size: byref<WindowSize>) =
        if appleArm64 then
            ioctlAppleArm64 (descriptor, request, 0n, 0n, 0n, 0n, 0n, 0n, &size)
        else
            ioctlFixed (descriptor, request, &size)

    [<DllImport("libc", SetLastError = true)>]
    extern nativeint read(int descriptor, byte[] buffer, unativeint count)

    [<DllImport("libc", SetLastError = true)>]
    extern nativeint write(int descriptor, byte& buffer, unativeint count)

    [<DllImport("libc", SetLastError = true)>]
    extern int ttyname_r(int descriptor, byte[] buffer, unativeint count)

    [<DllImport("libc", ExactSpelling = true, SetLastError = true)>]
    extern int ``open``([<MarshalAs(UnmanagedType.LPUTF8Str)>] string path, int flags)

    [<DllImport("libc", EntryPoint = "open", ExactSpelling = true, SetLastError = true)>]
    extern int openBytes(byte[] path, int flags)

    [<DllImport("libc", SetLastError = true)>]
    extern int close(int descriptor)

    [<DllImport("libc", SetLastError = true)>]
    extern int pipe([<Out>] int[] descriptors)

    [<DllImport("libc", EntryPoint = "fcntl", SetLastError = true)>]
    extern int private fcntlFixed(int descriptor, int command, int argument)

    [<DllImport("libc", EntryPoint = "fcntl", SetLastError = true)>]
    extern int private fcntlAppleArm64(
        int descriptor,
        int command,
        nativeint x2,
        nativeint x3,
        nativeint x4,
        nativeint x5,
        nativeint x6,
        nativeint x7,
        nativeint argument
    )

    let fcntl (descriptor, command, argument) =
        if appleArm64 then
            fcntlAppleArm64 (descriptor, command, 0n, 0n, 0n, 0n, 0n, 0n, nativeint argument)
        else
            fcntlFixed (descriptor, command, argument)

    [<DllImport("libc", EntryPoint = "write", SetLastError = true)>]
    extern nativeint writeBytes(int descriptor, byte[] buffer, unativeint count)

    [<DllImport("libc", EntryPoint = "poll", SetLastError = true)>]
    extern int private pollLinux([<In; Out>] PollDescriptor[] descriptors, unativeint count, int timeout)

    [<DllImport("libc", EntryPoint = "poll", SetLastError = true)>]
    extern int private pollDarwin([<In; Out>] PollDescriptor[] descriptors, uint32 count, int timeout)

    let poll (descriptors: PollDescriptor array, timeout) =
        if OperatingSystem.IsMacOS() then
            pollDarwin (descriptors, uint32 descriptors.Length, timeout)
        else
            pollLinux (descriptors, unativeint descriptors.Length, timeout)

    [<DllImport("libc", SetLastError = true)>]
    extern int isatty(int descriptor)

    [<DllImport("libc", EntryPoint = "poll", SetLastError = true)>]
    extern int private pollOneLinux(PollDescriptor& descriptor, unativeint count, int timeout)

    [<DllImport("libc", EntryPoint = "poll", SetLastError = true)>]
    extern int private pollOneDarwin(PollDescriptor& descriptor, uint32 count, int timeout)

    let pollOne (descriptor: byref<PollDescriptor>, timeout) =
        if OperatingSystem.IsMacOS() then
            pollOneDarwin (&descriptor, 1u, timeout)
        else
            pollOneLinux (&descriptor, 1un, timeout)
