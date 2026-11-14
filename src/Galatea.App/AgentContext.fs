namespace Galatea.App

open System
open System.IO
open Galatea.Core
open Galatea.Runtime

module internal AgentContext =

    let private operatingInstruction =
        use stream =
            typeof<HostConfiguration>.Assembly.GetManifestResourceStream "Galatea.instructions.md"
            |> Option.ofObj
            |> Option.defaultWith (fun () -> invalidOp "Missing bundled instructions.")

        use reader = new StreamReader(stream)
        reader.ReadToEnd()

    let private planPath notes session =
        Path.Combine(notes, "plan-" + SessionId.toText session + ".md")

    let activateNotes directory configured =
        let path =
            configured
            |> Option.defaultValue (Path.Combine(directory, "notes"))
            |> Path.GetFullPath

        let defaultRoot = Path.Combine(directory, "notes")

        if
            HostFilePath.within path directory
            || (HostFilePath.within directory path && not (HostFilePath.within defaultRoot path))
        then
            Error "The notes directory must not expose other application data."
        else
            Directory.CreateDirectory path |> ignore
            HostFileAuthority.tryCreate path [] |> Result.mapError _.Message

    let prefix limits directory (access: HostFileAccess) sandboxWorkspace workspaceDirectory (session: Session) =
        let notes = HostFileAuthority.root access.notes
        let fragments = ResizeArray<string>()
        fragments.Add operatingInstruction
        fragments.Add("Working directory: " + session.binding.workingDirectory)

        let notesAccessible =
            session.binding.tools.Contains "shell"
            && (sandboxWorkspace
                |> Option.exists (fun workspace -> HostFilePath.within workspace notes))

        if notesAccessible then
            fragments.Add(
                "Notes directory: "
                + notes
                + "\nOptional plan: "
                + planPath notes session.id
                + "\nShared notes index: "
                + Path.Combine(notes, "index.md")
            )

        let includeFile label path =
            try
                let bytes = BoundedIO.readDirectFile (int limits.maxInlineUtf8Bytes) label path

                let digest = ContentDigest.compute bytes |> ContentDigest.toText

                fragments.Add(label + " (" + path + ", sha256:" + digest + "):\n" + Utf8.decode bytes)
                Ok()
            with
            | :? InvalidDataException as failure -> Error failure.Message
            | :? Text.DecoderFallbackException -> Error(label + " must contain valid UTF-8.")

        let userInstructions = Path.Combine(directory, "AGENTS.md")

        let userAttributes =
            try
                Some(File.GetAttributes userInstructions)
            with
            | :? FileNotFoundException
            | :? DirectoryNotFoundException -> None

        let user =
            match userAttributes with
            | None -> Ok()
            | Some attributes ->
                if
                    attributes.HasFlag FileAttributes.Directory
                    || attributes.HasFlag FileAttributes.ReparsePoint
                then
                    Error "User instructions must be a regular file without links."
                else
                    includeFile "User instructions" userInstructions

        user
        |> Result.bind (fun () ->
            HostFileAccess.authorityFor access workspaceDirectory
            |> Result.bind (fun authority ->
                let root = HostFileAuthority.root authority
                let working = session.binding.workingDirectory

                let rec ancestors path remaining =
                    if remaining = 0 then
                        Error "Workspace instruction path is too deep."
                    elif HostFilePath.samePath path root then
                        Ok [ root ]
                    else
                        match Path.GetDirectoryName path |> Option.ofObj with
                        | None -> Error "Invalid workspace path."
                        | Some parent ->
                            ancestors parent (remaining - 1) |> Result.map (fun paths -> paths @ [ path ])

                let rec includeWorkspace =
                    function
                    | [] -> Ok()
                    | folder :: rest ->
                        let path = Path.Combine(folder, "AGENTS.md")

                        let included =
                            if File.Exists path then
                                HostFilePath.resolve HostFileLimits.defaults authority root path
                                |> Result.mapError _.Message
                                |> Result.bind (includeFile "Workspace instructions")
                            else
                                Ok()

                        included |> Result.bind (fun () -> includeWorkspace rest)

                let workspace =
                    if HostFilePath.within root working then
                        ancestors working 128 |> Result.bind includeWorkspace
                    else
                        Ok()

                workspace
                |> Result.bind (fun () -> Content.text limits (String.concat "\n\n" fragments))))
