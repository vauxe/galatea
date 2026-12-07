namespace Galatea.App.Backend

open System
open System.Buffers
open System.IO
open System.Security.Cryptography
open System.Text
open Galatea.App
open Galatea.App.Common

/// The instruction prefix of every model request: bundled operating instructions, the working directory,
/// user instructions, workspace instructions, and workspace memory.
module internal AgentInstructions =
    let private maximumFileBytes = 65_536
    let private maximumWorkspaceBytes = 65_536
    let private separator = "\n\n"

    let private slugCharacters =
        SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_-".AsSpan())

    let maximumMemoryLines = 200
    let maximumMemoryBytes = 16_384

    let memoryDirectory (dataDirectory: string) (working: string) =
        let canonical =
            HostFilePath.resolveRealPath working
            |> Result.defaultWith (fun _ -> Path.GetFullPath working)
            |> Path.TrimEndingDirectorySeparator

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

        let hash = SHA256.HashData(Utf8.encode canonical) |> Convert.ToHexStringLower

        Path.Combine(dataDirectory, "memory", slug + "-" + hash.Substring(0, 12))

    let memoryPath dataDirectory working =
        Path.Combine(memoryDirectory dataDirectory working, "MEMORY.md")

    let resolveMemoryDirectory dataDirectory working =
        HostFilePath.resolveRealPath dataDirectory
        |> Result.bind (fun root ->
            let expected = memoryDirectory root working

            HostFilePath.resolveRealPath expected
            |> Result.bind (fun resolved ->
                if HostFilePath.samePath expected resolved then
                    Ok resolved
                else
                    Error "the memory directory must stay within application data without links."))

    let private operating =
        lazy
            (use stream =
                typeof<HostConfiguration>.Assembly.GetManifestResourceStream "Galatea.instructions.md"
                |> Option.ofObj
                |> Option.defaultWith (fun () -> invalidOp "Missing bundled instructions.")

             use reader = new StreamReader(stream)

             reader.ReadToEnd().ReplaceLineEndings("\n").Split("\n## ", StringSplitOptions.RemoveEmptyEntries)
             |> Array.map (fun section ->
                 let section =
                     if section.StartsWith("## ", StringComparison.Ordinal) then
                         section.Substring 3
                     else
                         section

                 let header = section.IndexOf '\n'

                 if header < 0 then
                     section, ""
                 else
                     section.Substring(0, header), section.Substring(header + 1).Trim())
             |> Map.ofArray)

    /// A regular instruction file as text, or a note explaining why it was left out.
    let private readFile label (path: string) read =
        match
            BoundedIO.tryFile (fun () ->
                let attributes = File.GetAttributes path

                if
                    attributes.HasFlag FileAttributes.Directory
                    || attributes.HasFlag FileAttributes.ReparsePoint
                    || attributes.HasFlag FileAttributes.Device
                then
                    Error(label + " (" + path + ") was skipped: it must be a regular file without links.")
                else
                    Ok(label + " (" + path + "):\n" + read path))
        with
        | Ok value -> Some value
        | Error failure when BoundedIO.isMissing failure -> None
        | Error failure -> Some(Error(label + " (" + path + ") could not be read: " + failure.Message))

    let private readInstruction label path =
        readFile label path (fun file ->
            let bytes = BoundedIO.readDirectFile maximumFileBytes label file
            Utf8.decode bytes)

    let private readMemory path =
        use input = BoundedIO.openDirectFile path
        let bytes = Array.zeroCreate<byte> maximumMemoryBytes
        let count = input.ReadAtLeast(Span bytes, maximumMemoryBytes, false)
        let moreBytes = input.Length > int64 count
        let decoder = Utf8.decoder ()
        let chars = Array.zeroCreate<char> count
        let length = decoder.GetChars(bytes, 0, count, chars, 0, not moreBytes)
        let content = ReadOnlySpan(chars, 0, length)
        let mutable lineEnd = 0
        let mutable lines = 0

        while lineEnd < length && lines < maximumMemoryLines do
            let next = content.Slice(lineEnd).IndexOfAny('\r', '\n')

            if next < 0 then
                lineEnd <- length
            else
                lineEnd <- lineEnd + next + 1

                if lineEnd < length && content[lineEnd - 1] = '\r' && content[lineEnd] = '\n' then
                    lineEnd <- lineEnd + 1

                lines <- lines + 1

        let text = String(content.Slice(0, lineEnd))

        if moreBytes || lineEnd < length then
            text + "\n[Project memory truncated at 200 lines / 16 KiB.]"
        else
            text

    let private projectMemory directory working path =
        match resolveMemoryDirectory directory working with
        | Ok resolved ->
            readFile "Project memory" path (fun _ -> readMemory (Path.Combine(resolved, "MEMORY.md")))
            |> Option.map (Result.defaultWith id)
        | Error reason -> Some("Project memory (" + path + ") was skipped: " + reason)

    let private folders (working: string) =
        let rec up (path: string) acc remaining =
            if remaining = 0 then
                [ working ]
            else
                let marker = Path.Combine(path, ".git")
                let folders = path :: acc

                if Directory.Exists marker || File.Exists marker then
                    folders
                else
                    match Path.GetDirectoryName path |> Option.ofObj with
                    | Some parent -> up parent folders (remaining - 1)
                    | None -> [ working ]

        up (Path.TrimEndingDirectorySeparator working) [] 128

    let private workspaceEntry working canRead folder =
        let path = Path.Combine(folder, "AGENTS.md")

        readInstruction "Workspace instructions" path
        |> Option.map (function
            | Error diagnostic -> diagnostic, None
            | Ok full ->
                let relative = Path.GetRelativePath(working, path)
                let hint = if canRead then " Use read to inspect it." else ""

                let pointer =
                    $"Workspace instructions (%s{relative}) omitted to fit the workspace budget.%s{hint}"

                let extra = Utf8.byteCount full - Utf8.byteCount pointer

                if extra <= 0 then
                    full, None
                else
                    pointer, Some(extra, full))

    let private renderWorkspace entries =
        let separatorBytes = Utf8.byteCount separator

        let cost (text: string) = Utf8.byteCount text + separatorBytes
        // Charge a separator per entry and credit the absent trailing separator once.
        let capacity = maximumWorkspaceBytes + separatorBytes
        let reserved = entries |> List.sumBy (fst >> cost)
        let omission = "Outer workspace instructions omitted to fit the workspace budget."

        let rec reserve remaining kept =
            function
            | (brief, _) as entry :: outer when cost brief <= remaining ->
                reserve (remaining - cost brief) (entry :: kept) outer
            | _ -> remaining, List.rev kept

        let remaining, retained =
            if reserved <= capacity then
                capacity - reserved, entries
            else
                reserve (capacity - cost omission) [] entries

        let _, rendered =
            ((remaining, []), retained)
            ||> List.fold (fun (free, outerFirst) (brief, upgrade) ->
                match upgrade with
                | Some(extra, full) when extra <= free -> free - extra, full :: outerFirst
                | _ -> free, brief :: outerFirst)

        if reserved <= capacity then
            rendered
        else
            omission :: rendered

    let buildKey directory (settings: Galatea.Agent.InstructionKey) =
        let tools = settings.offeredTools

        if settings.rawPrompt then
            defaultArg settings.instructions ""
        else
            let instructions = settings.instructions
            let sections = operating.Value
            let persona = settings.profile |> Option.bind (fun _ -> instructions)

            [
                yield defaultArg persona sections["persona"]
                yield sections["environment"]
                if not tools.IsEmpty then
                    yield sections["tools"]
                for name in tools do
                    if name = "tool_search" then
                        yield "## tool_search" + separator + sections[name]
                    elif name <> "persona" && name <> "environment" && name <> "tools" then
                        yield! sections.TryFind name |> Option.toList
                yield "Working directory: " + defaultArg settings.directory "(none)"
                yield!
                    readInstruction "User instructions" (Path.Combine(directory, "AGENTS.md"))
                    |> Option.map (Result.defaultWith id)
                    |> Option.toList
                if persona.IsNone then
                    for text in Option.toList instructions do
                        yield "Session instructions:\n" + text
                for working in Option.toList settings.directory do
                    let memory = memoryPath directory working

                    yield!
                        folders working
                        |> List.rev
                        |> List.choose (workspaceEntry working (tools.Contains "read"))
                        |> renderWorkspace

                    yield "Project memory file (user-maintained, read-only for the assistant): " + memory
                    yield! projectMemory directory working memory |> Option.toList
            ]
            |> String.concat separator

    let build directory settings tools =
        buildKey directory (Galatea.Agent.InstructionKey.create settings tools)

    let forMode mode instructions =
        if mode = Galatea.Agent.PermissionMode.Plan then
            instructions + "\n\n## plan_mode\n\n" + operating.Value["plan_mode"]
        else
            instructions
