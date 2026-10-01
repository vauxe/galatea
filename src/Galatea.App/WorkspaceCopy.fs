namespace Galatea.App

open System
open System.IO
open System.Threading
open Galatea.Core
open Galatea.Runtime

module internal WorkspaceCopy =
    let private require =
        Result.defaultWith (fun failure -> invalidOp (sprintf "%A" failure))

    /// The destination remains inside inherited resources. File scopes are mapped
    /// to the copy; this does not create a process or network sandbox.
    let create
        (authority: LocalAuthority)
        (context: AttemptContext)
        (current: SessionBinding)
        (binding: SessionBinding)
        (cancellation: CancellationToken)
        =
        if
            not (Path.IsPathFullyQualified binding.workingDirectory)
            || (binding.readScope @ binding.writeScope
                |> List.exists (Path.IsPathFullyQualified >> not))
        then
            invalidOp "Workspace and scope paths must be absolute."

        let source = Path.GetFullPath binding.workingDirectory
        let copies = Path.Combine(source, "artifacts", "galatea", "delegates")
        let directory = Path.Combine(copies, CallId.toText context.callId)
        let destination = Path.Combine(directory, "work")
        let within = LocalFilePath.within

        let covers roots path =
            roots |> List.exists (fun root -> within root path)

        let overlaps roots path =
            roots |> List.exists (fun root -> within root path || within path root)

        let resolve path =
            LocalFiles.resolve FileTools.limits authority (LocalAuthority.root authority) path
            |> require

        resolve source |> ignore
        resolve directory |> ignore

        if not (Directory.Exists source) then
            invalidOp "The source workspace is unavailable."

        for inherited in [ context.binding; current ] do
            if
                not (Set.isSubset binding.tools inherited.tools)
                || not (binding.readScope |> List.forall (covers inherited.readScope))
                || not (binding.writeScope |> List.forall (covers inherited.writeScope))
            then
                invalidOp "An isolated workspace cannot widen inherited tools or paths."

            if
                not (
                    covers inherited.writeScope directory
                    && covers inherited.readScope destination
                    && covers inherited.readScope source
                )
            then
                invalidOp "An isolated workspace needs inherited read access and permission to create its copy."

        let meaning =
            [ "workspace-copy-v1"
              CallId.toText context.callId
              source
              Canonical.encodeFields binding.readScope
              Canonical.encodeFields binding.writeScope ]
            |> Canonical.encodeFields

        let receipt = Path.Combine(directory, "receipt")

        let verify () =
            resolve destination |> ignore
            resolve receipt |> ignore

            if
                not (Directory.Exists destination)
                || BoundedIO.readDirectFile 1_048_576 "workspace receipt" receipt |> Utf8.decode
                   <> meaning
            then
                invalidOp "An existing workspace copy does not match this delegation."

        if Directory.Exists directory then
            verify ()
        else
            Directory.CreateDirectory copies |> ignore
            let staging = Path.Combine(copies, ".capture-" + Guid.NewGuid().ToString("N"))
            let stagedWork = Path.Combine(staging, "work")
            Directory.CreateDirectory stagedWork |> ignore

            try
                let mutable remaining = 1_073_741_824L
                let mutable entries = 0
                let reads = [ binding.readScope; current.readScope; context.binding.readScope ]

                let rec copy depth fromPath toPath =
                    cancellation.ThrowIfCancellationRequested()

                    if depth > 64 then
                        invalidOp "Workspace copy exceeds 64 directory levels."

                    for path in Directory.EnumerateFileSystemEntries fromPath do
                        cancellation.ThrowIfCancellationRequested()
                        entries <- entries + 1

                        if entries > 100_000 then
                            invalidOp "Workspace copy exceeds 100000 entries."

                        let name = Path.GetFileName path |> Option.ofObj |> Option.get

                        if
                            name <> ".git"
                            && not (within copies path)
                            && not (LocalFilePath.excluded authority path)
                            && reads |> List.forall (fun roots -> overlaps roots path)
                        then
                            resolve path |> ignore
                            let target = Path.Combine(toPath, name)
                            let attributes = File.GetAttributes path

                            if attributes.HasFlag FileAttributes.Directory then
                                Directory.CreateDirectory target |> ignore
                                copy (depth + 1) path target
                            elif reads |> List.forall (fun roots -> covers roots path) then
                                remaining <- remaining - BoundedIO.copyDirectFile remaining path target cancellation

                                if not (OperatingSystem.IsWindows()) then
                                    let execute =
                                        File.GetUnixFileMode path
                                        &&& (UnixFileMode.UserExecute
                                             ||| UnixFileMode.GroupExecute
                                             ||| UnixFileMode.OtherExecute)

                                    File.SetUnixFileMode(
                                        target,
                                        UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| execute
                                    )

                copy 0 source stagedWork
                File.WriteAllText(Path.Combine(staging, "receipt"), meaning)

                try
                    Directory.Move(staging, directory)
                with :? IOException when Directory.Exists directory ->
                    verify ()
            finally
                if Directory.Exists staging then
                    Directory.Delete(staging, true)

        let map roots =
            roots
            |> List.map (fun root ->
                if within root source then
                    destination
                elif within source root then
                    Path.Combine(destination, Path.GetRelativePath(source, root))
                else
                    root)
            |> List.distinct

        { binding with
            workingDirectory = destination
            readScope = map binding.readScope
            writeScope = map binding.writeScope
            // The configured shell grants the original whole workspace; it cannot
            // enforce the copy's narrower file scope.
            tools = Set.remove "shell" binding.tools }
