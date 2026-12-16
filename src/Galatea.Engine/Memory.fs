namespace Galatea.Engine

open System
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.RegularExpressions
open System.Threading
open Galatea

[<RequireQualifiedAccess>]
type MemoryScope =
    | User
    | Project of projectId: string

type MemorySnapshot =
    {
        content: string
        sha256: string
        exists: bool
    }

[<RequireQualifiedAccess>]
type MemoryError =
    | Conflict of MemorySnapshot
    | TooLarge
    | Failed of string


module Memory =
    let private utf8 = UTF8Encoding(false, true)

    let private hash (bytes: byte[]) =
        SHA256.HashData bytes |> Convert.ToHexStringLower

    let private canonical path =
        HostPaths.resolveRealPath path
        |> Result.defaultWith (fun _ -> Path.GetFullPath path)

    let private pointer dir name =
        match Workspace.openNoFollowUnderRoot dir name with
        | Error _ -> None
        | Ok handle ->
            use file = handle

            if UnixFileStatus.handleType file <> 0x8000 then
                None
            else
                use stream = new FileStream(file, FileAccess.Read)
                let text = utf8.GetString(UnixFileStatus.readBounded stream 4096).Trim()

                if text.Length = 0 || text.Contains '\n' then
                    None
                else
                    Some text

    let private gitCommon cwd =
        let rec find dir =
            let path = Path.Combine(dir, ".git")

            match UnixFileStatus.entry path with
            // An empty .git mount can be a sandbox placeholder, not a repository.
            | Some(0x4000, _, _) when
                File.Exists(Path.Combine(path, "HEAD"))
                || Directory.Exists(Path.Combine(path, "worktrees"))
                || Directory.Exists(Path.Combine(path, "objects"))
                ->
                Some path
            | Some(0x8000, _, _) ->
                pointer dir ".git"
                |> Option.bind (fun value ->
                    if value.StartsWith("gitdir: ", StringComparison.Ordinal) then
                        Some(Path.GetFullPath(value.Substring(8).Trim(), dir))
                    else
                        None)
            | Some _ -> None
            | None ->
                match Path.GetDirectoryName dir with
                | null -> None
                | parent -> find parent

        find cwd
        |> Option.bind (fun git ->
            let git = canonical git

            let common =
                match pointer git "commondir" with
                | Some relative -> canonical (Path.GetFullPath(relative, git))
                | None -> git

            if Directory.Exists common then Some common else None)

    let projectIdForWorkspace cwd =
        let cwd = canonical cwd

        let key =
            Storage.protect (fun () -> gitCommon cwd)
            |> Result.defaultValue None
            |> Option.defaultValue cwd

        let name =
            Path.GetFileName(HostPaths.projectDirectoryFromGitCommon key).ToLowerInvariant()

        let slug =
            Regex.Replace(name, "[^a-z0-9_-]+", "-", RegexOptions.NonBacktracking).Trim('-', '_')

        let prefix =
            if slug = "" then
                "project"
            else
                slug.Substring(0, min 40 slug.Length)

        prefix + "-" + (hash (utf8.GetBytes key)).Substring(0, 16)

    let private location home scope =
        match scope with
        | MemoryScope.User -> Path.Combine(home, "memory"), "user.md"
        | MemoryScope.Project id -> Path.Combine(home, "memory", "projects"), (Storage.safeName id + ".md")

    let private snapshot exists bytes =
        {
            content = utf8.GetString(bytes: byte[])
            sha256 = hash bytes
            exists = exists
        }

    let private readAt dir name =
        match UnixFileStatus.entry (Path.Combine(dir, name)) with
        | None -> snapshot false Array.empty
        | Some(0x8000, _, _) ->
            use file =
                Workspace.openNoFollowUnderRoot dir name
                |> Result.defaultWith (IOException >> raise)

            use stream = new FileStream(file, FileAccess.Read)
            snapshot true (UnixFileStatus.readBounded stream 8192)
        | Some _ -> raise (IOException "Expected a regular memory file.")

    let read home scope =
        Storage.protect (fun () -> location home scope ||> readAt)

    let updateAsync home scope expectedSha256 (content: string) ct =
        backgroundTask {
            try
                if utf8.GetByteCount content > 8192 then
                    return Error MemoryError.TooLarge
                else
                    let dir, name = location home scope
                    let bytes = utf8.GetBytes content

                    return!
                        DirectoryWrites.run (Path.GetFullPath dir) ct (fun () ->
                            task {
                                Config.ensurePrivateDir home
                                Config.ensurePrivateDir (Path.Combine(home, "memory"))
                                Config.ensurePrivateDir dir
                                // Lock the stable directory inode, not the file that rename replaces.
                                let folder =
                                    Workspace.openNoFollowUnderRoot dir "."
                                    |> Result.defaultWith (IOException >> raise)

                                use lease = new UnixFileStatus.LockLease(folder)
                                do! DirectoryWrites.acquire lease "Memory is busy." ct
                                let current = readAt dir name

                                let matches =
                                    match expectedSha256 with
                                    | None -> not current.exists
                                    | Some expected -> current.sha256 = expected

                                if matches then
                                    UnixFileStatus.atomicWrite (Path.Combine(dir, name)) false (fun stream ->
                                        stream.Write bytes)

                                    return Ok(snapshot true bytes)
                                else
                                    return Error(MemoryError.Conflict current)
                            })
            with
            | :? IOException
            | :? InvalidDataException
            | :? ArgumentException
            | :? UnauthorizedAccessException as ex -> return Error(MemoryError.Failed ex.Message)
        }
