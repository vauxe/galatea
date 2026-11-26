namespace Galatea.App.Backend

open System
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.RegularExpressions
open Galatea.App
open Galatea.App.Common

/// The instruction prefix of every model request: bundled operating instructions, the working directory,
/// user instructions, workspace instructions, and workspace memory.
module internal AgentInstructions =
    let private maximumFileBytes = 65_536
    let maximumMemoryLines = 200
    let maximumMemoryBytes = 16_384

    let memoryDirectory (dataDirectory: string) (working: string) =
        let canonical =
            HostFilePath.resolveRealPath working
            |> Result.defaultWith (fun _ -> Path.GetFullPath working)
            |> Path.TrimEndingDirectorySeparator

        let segment = Path.GetFileName canonical |> nonNull
        let slug = Regex.Replace(segment, "[^a-zA-Z0-9_-]", "-").Trim '-'

        let slug =
            if slug.Length = 0 then
                "workspace"
            else
                slug.Substring(0, min 32 slug.Length)

        let hash =
            SHA256.HashData(Encoding.UTF8.GetBytes canonical) |> Convert.ToHexStringLower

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
        try
            let attributes = File.GetAttributes path

            if
                attributes.HasFlag FileAttributes.Directory
                || attributes.HasFlag FileAttributes.ReparsePoint
                || attributes.HasFlag FileAttributes.Device
            then
                Some(label + " (" + path + ") was skipped: it must be a regular file without links.")
            else
                Some(label + " (" + path + "):\n" + read path)
        with
        | :? FileNotFoundException
        | :? DirectoryNotFoundException -> None
        | :? IOException
        | :? InvalidDataException
        | :? UnauthorizedAccessException
        | :? NotSupportedException
        | :? DecoderFallbackException as failure ->
            Some(label + " (" + path + ") could not be read: " + failure.Message)

    let private readInstruction label path =
        readFile label path (fun file ->
            let bytes = BoundedIO.readDirectFile maximumFileBytes label file
            UTF8Encoding(false, true).GetString bytes)

    let private readMemory path =
        use input = BoundedIO.openDirectFile path
        let bytes = Array.zeroCreate<byte> maximumMemoryBytes
        let count = input.ReadAtLeast(Span bytes, maximumMemoryBytes, false)
        let moreBytes = input.Length > int64 count
        let decoder = UTF8Encoding(false, true).GetDecoder()
        let chars = Array.zeroCreate<char> count
        let length = decoder.GetChars(bytes, 0, count, chars, 0, not moreBytes)
        let content = String(chars, 0, length)

        let lineEnd =
            Regex.Matches(content, "\r\n|\r|\n")
            |> Seq.tryItem (maximumMemoryLines - 1)
            |> Option.map (fun newline -> newline.Index + newline.Length)
            |> Option.defaultValue content.Length

        if moreBytes || lineEnd < content.Length then
            content.Substring(0, lineEnd)
            + "\n[Project memory truncated at 200 lines / 16 KiB.]"
        else
            content

    let private projectMemory directory working path =
        match resolveMemoryDirectory directory working with
        | Ok resolved -> readFile "Project memory" path (fun _ -> readMemory (Path.Combine(resolved, "MEMORY.md")))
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

    let build directory working (tools: Set<string>) (profile: SessionProfile option) instructions =
        match profile with
        | Some { rawPrompt = true } -> defaultArg instructions ""
        | _ ->
            let memory = memoryPath directory working
            let sections = operating.Value
            let persona = profile |> Option.bind _.name |> Option.bind (fun _ -> instructions)

            [ yield defaultArg persona sections["persona"]
              yield sections["environment"]
              if not tools.IsEmpty then
                  yield sections["tools"]
              for name in tools do
                  if name <> "persona" && name <> "environment" && name <> "tools" then
                      yield! sections.TryFind name |> Option.toList
              yield "Working directory: " + working
              yield!
                  readInstruction "User instructions" (Path.Combine(directory, "AGENTS.md"))
                  |> Option.toList
              if persona.IsNone then
                  for text in Option.toList instructions do
                      yield "Session instructions:\n" + text
              for folder in folders working do
                  yield!
                      readInstruction "Workspace instructions" (Path.Combine(folder, "AGENTS.md"))
                      |> Option.toList
              yield "Project memory file (optional persistent notes across sessions): " + memory
              yield! projectMemory directory working memory |> Option.toList ]
            |> String.concat "\n\n"

    let forMode mode instructions =
        if mode = Galatea.Agent.PermissionMode.Plan then
            instructions + "\n\n## plan_mode\n\n" + operating.Value["plan_mode"]
        else
            instructions
