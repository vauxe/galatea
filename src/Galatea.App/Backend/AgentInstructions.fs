namespace Galatea.App.Backend

open System
open System.IO
open System.Text
open Galatea.Agent
open Galatea.App
open Galatea.App.Common

/// The instruction prefix of every model request: bundled operating instructions, the working directory,
/// user instructions, and workspace instructions from the workspace root down to the working directory.
module internal AgentInstructions =
    let private maximumFileBytes = 65_536

    let private operating =
        lazy
            (use stream =
                typeof<HostConfiguration>.Assembly.GetManifestResourceStream "Galatea.instructions.md"
                |> Option.ofObj
                |> Option.defaultWith (fun () -> invalidOp "Missing bundled instructions.")

             use reader = new StreamReader(stream)
             reader.ReadToEnd())

    /// A regular instruction file as text, or a note explaining why it was left out.
    let private readFile label (path: string) =
        try
            let attributes = File.GetAttributes path

            if
                attributes.HasFlag FileAttributes.Directory
                || attributes.HasFlag FileAttributes.ReparsePoint
            then
                Some(label + " (" + path + ") was skipped: it must be a regular file without links.")
            else
                let bytes = BoundedIO.readDirectFile maximumFileBytes label path
                Some(label + " (" + path + "):\n" + UTF8Encoding(false, true).GetString bytes)
        with
        | :? FileNotFoundException
        | :? DirectoryNotFoundException -> None
        | :? IOException
        | :? InvalidDataException
        | :? UnauthorizedAccessException
        | :? DecoderFallbackException as failure ->
            Some(label + " (" + path + ") could not be read: " + failure.Message)

    /// Directories from `root` down to `working`, or only `working` when it lies outside `root`.
    let private folders (root: string) (working: string) =
        let rec up (path: string) acc remaining =
            if remaining = 0 then
                acc
            elif HostFilePath.samePath path root then
                path :: acc
            else
                match Path.GetDirectoryName path |> Option.ofObj with
                | Some parent -> up parent (path :: acc) (remaining - 1)
                | None -> [ working ]

        if HostFilePath.within root working then
            up working [] 128
        else
            [ working ]

    let build (directory: string) (config: HostConfiguration) (session: Session) =
        let working = session.settings.directory
        let root = config.localRoot |> Option.defaultValue working

        [ operating.Value
          "Working directory: " + working
          yield!
              readFile "User instructions" (Path.Combine(directory, "AGENTS.md"))
              |> Option.toList
          for folder in folders root working do
              yield!
                  readFile "Workspace instructions" (Path.Combine(folder, "AGENTS.md"))
                  |> Option.toList ]
        |> String.concat "\n\n"
