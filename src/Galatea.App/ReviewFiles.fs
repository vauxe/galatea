namespace Galatea.App

open System
open System.IO
open System.Runtime.InteropServices
open System.Buffers.Binary
open Microsoft.Win32.SafeHandles
open System.Text.Json
open System.Threading
open Galatea.Core
open Galatea.Json
open Galatea.Runtime
open Galatea.App.ResultWorkflow

/// Descriptor-bound reads for reviewer evidence; this module never launches commands.
module private ReviewWorkspace =
    module private Native =
        [<DllImport("libc", EntryPoint = "syscall", SetLastError = true)>]
        extern nativeint openPath(nativeint number, int directory, string path, uint64[] how, unativeint size)

        [<DllImport("libc", SetLastError = true)>]
        extern int statx(int descriptor, string path, int flags, uint32 mask, byte[] buffer)

        [<DllImport("libc", SetLastError = true)>]
        extern nativeint realpath(string path, nativeint buffer)

        [<DllImport("libc")>]
        extern void free(nativeint pointer)

    /// Linux open(2) flags. Most values are shared across architectures, but arm, arm64, and ppc64le
    /// redefine O_DIRECTORY; their generic value would mean O_DIRECT and make openat2 fail with EINVAL.
    module private OpenFlags =
        let path = 0x200000UL // O_PATH
        let closeOnExec = 0x80000UL // O_CLOEXEC
        let nonBlocking = 0x800UL // O_NONBLOCK
        let readOnly = 0UL // O_RDONLY

        let directory =
            match RuntimeInformation.ProcessArchitecture with
            | Architecture.Arm
            | Architecture.Arm64
            | Architecture.Ppc64le -> 0x4000UL
            | _ -> 0x10000UL

    let canonical (path: string) =
        Path.GetFullPath(path).TrimEnd('/')
        |> fun value -> if value = "" then "/" else value

    let within (root: string) (path: string) =
        path = root
        || path.StartsWith(root.TrimEnd('/') + "/", StringComparison.Ordinal)

    let private overlap left right = within left right || within right left

    let private physical path =
        let pointer = Native.realpath (path, 0n)

        if pointer = 0n then
            Error("Cannot resolve protected path: " + path)
        else
            try
                Ok(Marshal.PtrToStringUTF8 pointer |> nonNull |> canonical)
            finally
                Native.free pointer

    let private validate dataRoot path =
        result {
            do! check (OperatingSystem.IsLinux()) "Reviewer file inspection requires Linux."
            let! dataRoot = physical dataRoot
            let path = canonical path

            do! check (not (overlap path dataRoot)) "Reviewer workspace must not overlap backend application data."
            return path
        }

    let private openHandle directory path flags resolve =
        let fd = Native.openPath (437n, directory, path, [| flags; 0UL; resolve |], 24un)

        if fd < 0n then
            Error(sprintf "Cannot open resource path (errno %d)." (Marshal.GetLastPInvokeError()))
        else
            Ok(new SafeFileHandle(fd, true))

    let private kind (handle: SafeFileHandle) =
        let status = Array.zeroCreate<byte> 256

        if Native.statx (int (handle.DangerousGetHandle()), "", 0x1000, 1u, status) <> 0 then
            Error "Cannot inspect resource type."
        else
            Ok(BinaryPrimitives.ReadUInt16LittleEndian(status.AsSpan(28, 2)) &&& 0xf000us)

    /// BENEATH + NO_SYMLINKS binds every lookup to the pinned workspace, including across renames.
    let openRead dataRoot workspace path directory =
        result {
            let! workspace = validate dataRoot workspace
            let path = canonical path
            do! check (within workspace path) "Inspection is limited to the session workspace."

            use! root =
                openHandle -100 workspace (OpenFlags.path ||| OpenFlags.directory ||| OpenFlags.closeOnExec) 0x06UL

            let relative = Path.GetRelativePath(workspace, path)

            let flags =
                OpenFlags.readOnly
                ||| OpenFlags.closeOnExec
                ||| OpenFlags.nonBlocking
                ||| (if directory then OpenFlags.directory else 0UL)

            let! handle = openHandle (int (root.DangerousGetHandle())) relative flags 0x0eUL

            match kind handle with
            | Ok found when found = (if directory then 0x4000us else 0x8000us) -> return handle
            | Ok _ ->
                handle.Dispose()
                return! Error "Unexpected inspection resource type."
            | Error reason ->
                handle.Dispose()
                return! Error reason
        }

/// Shape of the `review_files` arguments. Field names are the JSON member names.
module ReviewFilesArguments =
    type ReviewFiles =
        { operation: string
          path: string
          offset: int option }

/// Independent inspection authority: root workspace read-only, no host account authority or network.
module internal ReviewFiles =
    let declaration =
        ToolContracts.declaration
            "review_files"
            "Inspect untrusted evidence inside the session workspace. Read UTF-8 regular files or list directory entry names. No writes, network, commands, or access outside the workspace. Paths with symlink components are refused. Output is bounded; use byte offset for subsequent reads."
            """{"type":"object","properties":{"operation":{"type":"string","enum":["read","list"]},"path":{"type":"string"},"offset":{"type":"integer","minimum":0,"maximum":1048576}},"required":["operation","path"],"additionalProperties":false}"""

    let private parse (arguments: ExactText) =
        StrictJson.decode<ReviewFilesArguments.ReviewFiles> (ExactText.value arguments)
        |> Result.bind (fun dto ->
            let offset = Option.defaultValue 0 dto.offset

            if dto.operation <> "read" && dto.operation <> "list" then
                Error "$.operation must be read or list."
            elif String.IsNullOrWhiteSpace dto.path || dto.path.Contains '\000' then
                Error "$.path must be nonempty text without NUL."
            elif offset < 0 || offset > 1048576 then
                Error "$.offset must be between 0 and 1048576."
            elif dto.operation = "list" && offset <> 0 then
                Error "$.offset is not accepted by list."
            else
                Ok(dto.operation, dto.path, offset))

    let private listing (handle: SafeFileHandle) (cancellation: CancellationToken) =
        use output = new MemoryStream()
        let descriptor = "/proc/self/fd/" + string<int> (int (handle.DangerousGetHandle()))
        use entries = Directory.EnumerateFileSystemEntries(descriptor).GetEnumerator()

        while output.Length <= 4096L && entries.MoveNext() do
            cancellation.ThrowIfCancellationRequested()
            let name = Path.GetFileName(entries.Current) |> nonNull |> Utf8.encode
            output.Write(name)
            output.WriteByte 0uy

        let bytes = output.ToArray()
        if bytes.Length > 4097 then bytes[..4096] else bytes

    let private fileBytes (handle: SafeFileHandle) offset (cancellation: CancellationToken) =
        use stream = new FileStream(handle, FileAccess.Read)
        stream.Seek(int64 offset, SeekOrigin.Begin) |> ignore
        let bytes = Array.zeroCreate<byte> 4097
        let mutable count = 0
        let mutable ended = false

        while count < bytes.Length && not ended do
            cancellation.ThrowIfCancellationRequested()
            let read = stream.Read(bytes, count, bytes.Length - count)
            count <- count + read
            ended <- read = 0

        bytes[.. count - 1]

    /// Length of the longest whole-code-point prefix within the output bound.
    let private textLength (bytes: byte[]) truncated =
        let maximum = min 4096 bytes.Length
        let mutable length = 0
        let mutable reading = true
        let mutable valid = true

        while length < maximum && reading && valid do
            let mutable rune = Unchecked.defaultof<Text.Rune>
            let mutable consumed = 0

            match Text.Rune.DecodeFromUtf8(bytes.AsSpan(length, maximum - length), &rune, &consumed) with
            | Buffers.OperationStatus.Done -> length <- length + consumed
            | Buffers.OperationStatus.NeedMoreData when truncated -> reading <- false
            | _ -> valid <- false

        if valid then
            Ok length
        else
            Error "Inspection requires UTF-8 text and a code-point-aligned offset."

    let private inspect dataRoot workspace operation requested offset cancellation =
        result {
            let path = Path.GetFullPath(requested, workspace)
            let workspace = Path.GetFullPath(workspace).TrimEnd('/')
            let directory = operation = "list"
            use! handle = ReviewWorkspace.openRead dataRoot workspace path directory

            let bytes =
                if directory then
                    listing handle cancellation
                else
                    fileBytes handle offset cancellation

            let truncated = bytes.Length > 4096
            let! length = textLength bytes truncated

            let length =
                if directory && truncated then
                    Array.LastIndexOf(bytes, 0uy, max 0 (length - 1), length) + 1
                else
                    length

            let bytes = bytes[.. length - 1]
            let text = Utf8.decode bytes

            if directory then
                return
                    JsonSerializer.Serialize
                        {| path = path
                           entries = text.Split('\000', StringSplitOptions.RemoveEmptyEntries)
                           truncated = truncated |}
            else
                return
                    JsonSerializer.Serialize
                        {| path = path
                           offset = offset
                           next_offset = offset + bytes.Length
                           text = text
                           truncated = truncated |}
        }

    let execute limits (store: Store) (workspace: string) (arguments: ExactText) (cancellation: CancellationToken) =
        let content text =
            Content.text limits text |> Result.defaultWith invalidOp

        let refuse reason =
            Problem.create (content ("Inspection refused: " + UnicodeText.prefixUtf8Bytes 512L reason))

        ToolContracts.guardExecution limits cancellation (fun () ->
            task {
                cancellation.ThrowIfCancellationRequested()

                let inspected =
                    parse arguments
                    |> Result.bind (fun (operation, requested, offset) ->
                        let dataRoot = (Directory.GetParent(store.Directory) |> nonNull).FullName
                        inspect dataRoot workspace operation requested offset cancellation)

                match inspected with
                | Ok output -> return CallOutcome.Returned(Some(content output))
                | Error reason -> return CallOutcome.Refused(refuse reason)
            })
