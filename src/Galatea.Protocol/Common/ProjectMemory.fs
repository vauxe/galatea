namespace Galatea.App.Common

open System
open System.Buffers
open System.IO
open System.Text
open System.Threading

module internal ProjectMemory =
    let maximumLines = 200
    let maximumBytes = 16_384
    let maximumEditReadBytes = 65_536

    let private slugCharacters =
        SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_-".AsSpan())

    let private directoryFromIdentity (dataDirectory: string) (canonical: string) =
        let segment = Path.GetFileName canonical

        let slug =
            if segment.AsSpan().ContainsAnyExcept(slugCharacters) then
                String.map (fun c -> if slugCharacters.Contains c then c else '-') segment
            else
                segment

        let slug = slug.Trim '-'

        let slug =
            if slug.Length = 0 then
                "workspace"
            else
                slug.Substring(0, min 32 slug.Length)

        let hash = ContentDigest.compute (Utf8.encode canonical) |> ContentDigest.toText

        // The user may select an application directory through a system or GALATEA_HOME alias.
        let root =
            HostFilePath.resolveRealPath dataDirectory
            |> Result.defaultWith (fun _ -> Path.GetFullPath dataDirectory)

        Path.Combine(root, "memory", slug + "-" + hash.Substring(0, 12))

    let directory dataDirectory workspace =
        HostFilePath.resolveRealPath workspace
        |> Result.defaultWith (fun _ -> Path.GetFullPath workspace)
        |> Path.TrimEndingDirectorySeparator
        |> directoryFromIdentity dataDirectory

    let path dataDirectory workspace =
        Path.Combine(directory dataDirectory workspace, "MEMORY.md")

    let private io missing action =
        match BoundedIO.tryFile action with
        | Ok outcome -> outcome
        | Error failure when BoundedIO.isMissing failure -> missing
        | Error(:? DecoderFallbackException) -> Error "Project memory must contain valid UTF-8 text."
        | Error failure -> Error failure.Message

    let private resolveDirectoryOf (file: string) =
        let directory = Path.GetDirectoryName file |> nonNull
        let expected = Ok directory
        io expected (fun () -> SafeFs.withFileParent file (fun _ _ -> expected))

    let resolveDirectory dataDirectory workspace =
        resolveDirectoryOf (path dataDirectory workspace)

    let private lineCountAndPrefix (content: string) =
        let mutable offset = 0
        let mutable lines = 0
        let mutable prefix = content.Length

        while offset < content.Length do
            let next = content.AsSpan(offset).IndexOfAny('\r', '\n')

            if next < 0 then
                offset <- content.Length
            else
                offset <- offset + next + 1

                if offset < content.Length && content[offset - 1] = '\r' && content[offset] = '\n' then
                    offset <- offset + 1

            lines <- lines + 1

            if lines = maximumLines then
                prefix <- offset

        lines, prefix

    let private limitError lines bytes =
        Error
            $"Project memory has {lines} lines and {bytes} bytes. Limits are {maximumLines} lines and {maximumBytes} bytes. Shorten the content and try again."

    let private validate (content: string) =
        if content.Contains '\000' then
            Error "Project memory must not contain NUL characters."
        else
            try
                let length = Utf8.byteCount content
                let lines, _ = lineCountAndPrefix content

                if length > maximumBytes || lines > maximumLines then
                    limitError lines length
                else
                    Ok()
            with :? EncoderFallbackException ->
                Error "Project memory must contain valid UTF-8 text."

    [<RequireQualifiedAccess>]
    type private Read =
        | Strict
        | Editor
        | Instructions

    let private readAt mode parent name =
        if not (SafeFs.regularFileAt parent name) then
            Ok None
        else
            use input = SafeFs.openAt parent name

            let limit =
                if mode = Read.Editor then
                    maximumEditReadBytes
                else
                    maximumBytes

            let bytes = Array.zeroCreate<byte> limit
            let count = input.ReadAtLeast(Span bytes, limit, false)
            let moreBytes = input.ReadByte() >= 0

            if moreBytes && mode <> Read.Instructions then
                let size = max (int64 count + 1L) input.Length
                Error $"Project memory has {size} bytes. The byte limit is {limit}. Shorten the content and try again."
            else
                let decoder = Utf8.decoder ()
                let chars = Array.zeroCreate<char> count
                let length = decoder.GetChars(bytes, 0, count, chars, 0, not moreBytes)
                let content = String(chars, 0, length)
                let lines, prefix = lineCountAndPrefix content

                if content.Contains '\000' then
                    Error "Project memory must not contain NUL characters."
                elif mode = Read.Instructions && (moreBytes || lines > maximumLines) then
                    Ok(
                        Some(
                            content.Substring(0, prefix)
                            + $"\n[Project memory truncated at {maximumLines} lines / {maximumBytes / 1024} KiB.]"
                        )
                    )
                elif mode = Read.Strict && lines > maximumLines then
                    limitError lines count
                else
                    Ok(Some content)

    let private readFile mode file =
        io (Ok None) (fun () -> SafeFs.withFileParent file (readAt mode))

    // The shared host can execute multiple calls against the same file in parallel.
    let private mutation = Lock()

    let private mutate file create missing action =
        Galatea.Sync.withLock mutation (fun () ->
            io missing (fun () ->
                let edit parent name =
                    SafeFs.withDirectoryLock parent (fun () ->
                        io (Error "The project memory file changed during this operation.") (fun () ->
                            action parent name))

                if create then
                    SafeFs.withPrivateFileParent file 2 edit
                else
                    SafeFs.withFileParent file edit))

    let private lostDirectory =
        Error "The Galatea data directory or memory path no longer exists."

    let private writeAt parent name content =
        SafeFs.writePrivateAt parent name (Utf8.encode content)
        Ok()

    type File =
        private
        | MemoryFile of string

        member this.Path =
            let (MemoryFile file) = this
            file

        member this.Read() = readFile Read.Strict this.Path

        member this.ReadForEdit() = readFile Read.Editor this.Path

        member this.ResolveDirectory() = resolveDirectoryOf this.Path

        member this.Write(content) =
            validate content
            |> Result.bind (fun () ->
                mutate this.Path true lostDirectory (fun parent name -> writeAt parent name content))

        member this.Append(content) =
            validate content
            |> Result.bind (fun () ->
                mutate this.Path true lostDirectory (fun parent name ->
                    readAt Read.Strict parent name
                    |> Result.bind (fun old ->
                        let combined = defaultArg old "" + content

                        validate combined |> Result.bind (fun () -> writeAt parent name combined))))

        member this.Clear() =
            mutate this.Path false (Ok false) (fun parent name -> Ok(SafeFs.deleteRegularAt parent name))

        member this.SaveEdit(expected, content) =
            let stale =
                Error "Project memory changed while the editor was open. Reopen it to edit the latest text."

            let clearing = content = ""

            let missing =
                if clearing && Option.isNone expected then Ok()
                elif clearing then stale
                else lostDirectory

            validate content
            |> Result.bind (fun () ->
                mutate this.Path (not clearing) missing (fun parent name ->
                    readAt Read.Editor parent name
                    |> Result.bind (fun current ->
                        if current <> expected then
                            stale
                        elif clearing then
                            SafeFs.deleteRegularAt parent name |> ignore
                            Ok()
                        else
                            writeAt parent name content)))

    let forWorkspace dataDirectory workspace =
        MemoryFile(path dataDirectory workspace)

    // The host already canonicalized the Workspace when binding it. Permissions must keep naming
    // that same memory file if a working directory is later replaced with a symlink.
    let forBoundWorkspace dataDirectory workspace =
        let canonical = Path.GetFullPath workspace |> Path.TrimEndingDirectorySeparator
        MemoryFile(Path.Combine(directoryFromIdentity dataDirectory canonical, "MEMORY.md"))

    let readForInstructions (file: File) = readFile Read.Instructions file.Path
