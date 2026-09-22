namespace Galatea.App

open System
open System.IO
open Galatea.Core

module internal SkillMaterialization =
    let private require =
        Result.defaultWith (fun failure -> invalidOp (sprintf "%A" failure))

    let private noLinks path =
        let rec check (path: string) =
            if File.Exists path || Directory.Exists path then
                if (File.GetAttributes path).HasFlag FileAttributes.ReparsePoint then
                    invalidOp "Skill copies must not traverse links."

            let parent = Path.GetDirectoryName path |> Option.ofObj

            parent
            |> Option.filter (fun value -> value <> path && value <> "")
            |> Option.iter check

        check (Path.GetFullPath path)

    let private capture directory =
        noLinks directory
        let files = ResizeArray<string * byte[] * bool>()
        let mutable total = 0L
        let mutable entries = 0

        let rec walk depth current =
            if depth > 32 then
                invalidOp "Skill package exceeds the directory depth limit."

            for path in Directory.EnumerateFileSystemEntries current do
                entries <- entries + 1

                if entries > 1024 then
                    invalidOp "Skill package exceeds 1024 entries."

                let attributes = File.GetAttributes path

                if attributes.HasFlag FileAttributes.ReparsePoint then
                    invalidOp "Skill packages must not contain links."

                if attributes.HasFlag FileAttributes.Directory then
                    walk (depth + 1) path
                else
                    let bytes = BoundedIO.readDirectFile 1_048_576 "skill package file" path
                    total <- total + bytes.LongLength

                    if total > 16_777_216L then
                        invalidOp "Skill package exceeds 16 MiB."

                    let executable =
                        not (OperatingSystem.IsWindows())
                        && (File.GetUnixFileMode path
                            &&& (UnixFileMode.UserExecute
                                 ||| UnixFileMode.GroupExecute
                                 ||| UnixFileMode.OtherExecute))
                           <> enum<UnixFileMode> 0

                    files.Add(Path.GetRelativePath(directory, path), bytes, executable)

        walk 0 directory
        files |> Seq.sortBy (fun (name, _, _) -> name) |> Seq.toList

    let private digest files =
        files
        |> List.collect (fun (name, bytes, executable) ->
            let mode = if executable then "x" else "-"

            [ name
              ContentDigest.compute Int64.MaxValue bytes |> require |> ContentDigest.toText
              mode ])
        |> Canonical.fields
        |> Utf8.encode
        |> ContentDigest.compute Int64.MaxValue
        |> require

    /// Versioned directories avoid replacing resources used by an already running shell.
    let create root name source =
        if LocalFilePath.within (Path.GetFullPath source) (Path.GetFullPath root) then
            invalidOp "Skill copies must be outside their source package."

        let files = capture source
        let version = digest files
        let destination = Path.Combine(root, name, ContentDigest.toText version)
        noLinks destination

        if Directory.Exists destination then
            if digest (capture destination) <> version then
                invalidOp "The saved Skill copy was modified."
        else
            let parent = Path.GetDirectoryName destination |> Option.ofObj |> Option.get
            Directory.CreateDirectory parent |> ignore
            let staging = Path.Combine(parent, ".capture-" + Guid.NewGuid().ToString("N"))
            Directory.CreateDirectory staging |> ignore

            try
                for relative, bytes, executable in files do
                    let path = Path.Combine(staging, relative)

                    Directory.CreateDirectory(Path.GetDirectoryName path |> Option.ofObj |> Option.get)
                    |> ignore

                    File.WriteAllBytes(path, bytes)

                    if OperatingSystem.IsWindows() then
                        File.SetAttributes(path, FileAttributes.ReadOnly)
                    else
                        let mode =
                            UnixFileMode.UserRead ||| UnixFileMode.GroupRead ||| UnixFileMode.OtherRead

                        File.SetUnixFileMode(
                            path,
                            if executable then
                                mode
                                ||| UnixFileMode.UserExecute
                                ||| UnixFileMode.GroupExecute
                                ||| UnixFileMode.OtherExecute
                            else
                                mode
                        )

                Directory.Move(staging, destination)
            finally
                if Directory.Exists staging then
                    for path in Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories) do
                        File.SetAttributes(path, FileAttributes.Normal)

                    Directory.Delete(staging, true)

        let versions =
            files
            |> List.map (fun (name, bytes, _) -> name, ContentDigest.compute Int64.MaxValue bytes |> require)
            |> Map.ofList

        destination, version, versions
