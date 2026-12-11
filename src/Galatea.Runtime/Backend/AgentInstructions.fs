namespace Galatea.App.Backend

open Galatea.Core
open System
open System.IO
open Galatea.Agent
open Galatea.App
open Galatea.App.Common

/// The instruction prefix of every model request: bundled operating instructions, the working directory,
/// user instructions, workspace instructions, and workspace memory.
module internal AgentInstructions =
    let private maximumFileBytes = 65_536
    let private maximumWorkspaceBytes = 65_536
    let private separator = "\n\n"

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

    let private projectMemory blindReview (file: ProjectMemory.File) =
        match ProjectMemory.readForInstructions file with
        | Ok(Some content) when blindReview -> Some $"Project memory:\n{content}"
        | Ok(Some content) -> Some $"Project memory ({file.Path}):\n{content}"
        | Ok None -> None
        | Error _ when blindReview -> Some "Project memory could not be included."
        | Error reason -> Some $"Project memory ({file.Path}) was skipped: {reason}"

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

    let buildKey directory (settings: InstructionKey) =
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
                if not settings.extraDirs.IsEmpty then
                    yield
                        "Additional directories:\n"
                        + (settings.extraDirs
                           |> List.map (fun extra ->
                               let access =
                                   match extra.access with
                                   | WorkspaceAccess.ReadOnly -> "read-only"
                                   | WorkspaceAccess.ReadWrite -> "read-write"

                               $"- %s{extra.path} (%s{access})")
                           |> String.concat "\n")
                yield!
                    readInstruction "User instructions" (Path.Combine(directory, "AGENTS.md"))
                    |> Option.map (Result.defaultWith id)
                    |> Option.toList
                if persona.IsNone then
                    for text in Option.toList instructions do
                        yield "Session instructions:\n" + text

                for working in Option.toList settings.directory do
                    yield!
                        folders working
                        |> List.rev
                        |> List.choose (workspaceEntry working (tools.Contains "read"))
                        |> renderWorkspace

                for workspace in Workspace.projectMemoryDirectory settings.workspace |> Option.toList do
                    let file = ProjectMemory.forBoundWorkspace directory workspace
                    let blindReview = Workspace.isBlindReview settings.workspace

                    if not blindReview then
                        if tools.Contains BuiltInTool.Memory then
                            yield "Project memory file (editable with the memory tool): " + file.Path
                        else
                            yield
                                "Project memory file (user-maintained, read-only for the assistant): "
                                + file.Path

                    yield! projectMemory blindReview file |> Option.toList
            ]
            |> String.concat separator

    let forMode mode instructions =
        if mode = PermissionMode.Plan then
            instructions + "\n\n## plan_mode\n\n" + operating.Value["plan_mode"]
        else
            instructions
