namespace Galatea.Agent

open Galatea.Core
open System
open System.IO
open Microsoft.Data.Sqlite
open Galatea.UnixFileStatus
open StoreSql

type internal MigratedSession =
    {
        id: SessionId
        selector: string option
        workspace: (string * string) option
        oldExtraDirs: ExtraDir list
        newExtraDirs: ExtraDir list
    }

    member this.remappedExtraDirs =
        List.zip this.oldExtraDirs this.newExtraDirs
        |> List.choose (fun (oldDir, newDir) ->
            if oldDir.path <> newDir.path then
                Some(oldDir.path, newDir.path)
            else
                None)

type internal StoreMigrationPlan =
    {
        oldDirectory: string
        newDirectory: string
        sessions: MigratedSession list
    }

module internal StoreMigration =
    let private isFilesystemRoot (path: string) = isNull (Path.GetDirectoryName path)

    let private normalizeInput (cwd: string) (label: string) (raw: string) =
        if String.IsNullOrWhiteSpace raw || raw.Contains '\u0000' then
            Error $"{label} directory must be nonempty and contain no NUL characters."
        else
            Galatea.HostPaths.fullPathFrom cwd raw
            |> Result.bind Galatea.HostPaths.resolveRealPath
            |> Result.map Path.TrimEndingDirectorySeparator

    let resolveDirectories (cwd: string) (oldDirectory: string) (newDirectory: string) =
        match normalizeInput cwd "Source" oldDirectory, normalizeInput cwd "Destination" newDirectory with
        | Error reason, _ -> Error reason
        | _, Error reason -> Error reason
        | Ok resolvedOld, Ok resolvedNew ->
            if isFilesystemRoot resolvedOld then
                Error "Cannot migrate from the filesystem root '/'."
            elif isFilesystemRoot resolvedNew then
                Error "Cannot migrate to the filesystem root '/'."
            elif not (Directory.Exists resolvedNew) then
                Error $"Destination directory does not exist or is not a directory: '{resolvedNew}'."
            elif Galatea.HostPaths.samePath resolvedOld resolvedNew then
                Error $"Source and destination resolve to the same directory: '{resolvedNew}'."
            else
                Ok(resolvedOld, resolvedNew)

    let private hasDirectoryPrefix (directory: string) (path: string) =
        path.StartsWith(directory, StringComparison.Ordinal)
        && (path.Length = directory.Length
            || path[directory.Length] = Path.DirectorySeparatorChar)

    let tryRemapPath (oldDirectory: string) (newDirectory: string) (storedPath: string) =
        let normalized = Path.TrimEndingDirectorySeparator storedPath

        if hasDirectoryPrefix oldDirectory normalized then
            Some(newDirectory + normalized.Substring oldDirectory.Length)
        else
            None

    let formatSessionIdentity (SessionId id) (selector: string option) =
        match selector with
        | Some sel when sel <> id -> $"{sel} ({id})"
        | _ -> id

    let private realPath path =
        Galatea.HostPaths.resolveRealPath path
        |> Result.defaultWith (fun reason -> raise (IOException reason))

    let private checkMigratedExtraDirs protectedPaths workspace session =
        ExtraDir.validate workspace session.newExtraDirs
        |> Result.bind (fun () ->
            match Workspace.directory workspace, session.newExtraDirs with
            | Some primary, _ :: _ ->
                let realPrimary =
                    Galatea.HostPaths.resolveRealPath primary
                    |> Result.defaultValue (Path.TrimEndingDirectorySeparator primary)

                if
                    session.newExtraDirs
                    |> List.exists (fun directory -> Galatea.HostPaths.samePath realPrimary directory.path)
                then
                    Error $"An extra directory resolves to primary workspace '{primary}'."
                else
                    Ok()
            | _ -> Ok())
        |> Result.bind (fun () ->
            match
                session.remappedExtraDirs
                |> List.tryFind (fun (_, newPath) ->
                    List.exists (StoreWorktrees.protectsOverlap newPath) protectedPaths)
            with
            | Some(_, newPath) ->
                Error $"Target extra directory '{newPath}' overlaps a managed worktree or protected directory."
            | None -> Ok())

    let plan (tx: SqliteTransaction) oldDirectory newDirectory protectedDirectories =
        let remapPath = tryRemapPath oldDirectory newDirectory

        let candidates =
            query
                tx
                $"""SELECT {StoreSessions.sessionColumns}, needs_recovery,
                           EXISTS (SELECT 1 FROM tasks t WHERE t.session_id = sessions.id AND t.done = 0)
                    FROM sessions WHERE workspace_path IS NOT NULL OR extra_dirs <> '[]'
                    ORDER BY created_at, id;"""
                []
                (fun reader ->
                    StoreSessions.readSession reader,
                    reader.GetBoolean StoreSessions.sessionColumnCount,
                    reader.GetBoolean(StoreSessions.sessionColumnCount + 1))
            |> List.choose (fun (session, needsRecovery, hasUnfinishedTasks) ->
                let workspace, nextWorkspace =
                    match session.settings.workspace with
                    | Workspace.Dir(path, access) ->
                        match remapPath path with
                        | Some next -> Some(Path.TrimEndingDirectorySeparator path, next), Workspace.Dir(next, access)
                        | None -> None, session.settings.workspace
                    | _ -> None, session.settings.workspace

                let oldExtraDirs = session.settings.extraDirs

                let newExtraDirs =
                    oldExtraDirs
                    |> List.map (fun directory ->
                        match remapPath directory.path with
                        | None -> directory
                        | Some newPath ->
                            { directory with
                                path = Path.TrimEndingDirectorySeparator(realPath newPath)
                            })

                if workspace.IsSome || newExtraDirs <> oldExtraDirs then
                    Some(
                        {
                            id = session.id
                            selector = session.selector
                            workspace = workspace
                            oldExtraDirs = oldExtraDirs
                            newExtraDirs = newExtraDirs
                        },
                        needsRecovery,
                        hasUnfinishedTasks,
                        nextWorkspace
                    )
                else
                    None)

        let unsettled =
            candidates
            |> List.choose (fun (session, needsRecovery, hasUnfinishedTasks, _) ->
                if needsRecovery || hasUnfinishedTasks then
                    let reasons =
                        [
                            if needsRecovery then
                                "needs recovery"
                            if hasUnfinishedTasks then
                                "unfinished tasks"
                        ]
                        |> String.concat ", "

                    Some $"{formatSessionIdentity session.id session.selector} [{reasons}]"
                else
                    None)

        let liveWorktrees =
            query tx "SELECT id, repo_root, path FROM worktrees WHERE state <> 'reclaimed' ORDER BY id;" [] (fun r ->
                r.GetString 0, r.GetString 1, r.GetString 2)

        let blockingWorktrees =
            liveWorktrees
            |> List.choose (fun (id, repoRoot, _) ->
                if hasDirectoryPrefix oldDirectory (Path.TrimEndingDirectorySeparator repoRoot) then
                    Some id
                else
                    None)

        let matchedSessions = candidates |> List.map (fun (session, _, _, _) -> session)

        let targetPaths =
            newDirectory
            :: (matchedSessions |> List.choose (fun session -> Option.map snd session.workspace))
            |> List.distinct

        let overlap =
            liveWorktrees
            |> List.tryPick (fun (wtId, _, wtPath) ->
                targetPaths
                |> List.tryPick (fun target ->
                    if StoreWorktrees.overlaps target wtPath then
                        Some(wtId, wtPath, target)
                    else
                        None))

        if not unsettled.IsEmpty then
            let affected = String.concat ", " unsettled

            Error
                $"Cannot migrate while matching Sessions have unsettled work: {affected}. Start Galatea to recover or settle them, then stop the host before migrating."
        elif not blockingWorktrees.IsEmpty then
            let ids = String.concat ", " blockingWorktrees

            Error
                $"Cannot migrate while non-reclaimed managed worktrees reference '{oldDirectory}': {ids}. Run 'galatea worktrees apply' or 'galatea worktrees prune' first."
        else
            match overlap with
            | Some(wtId, wtPath, target) ->
                Error
                    $"Cannot migrate because target workspace path '{target}' overlaps managed worktree '{wtId}' ('{wtPath}')."
            | None ->
                let protectedPaths =
                    protectedDirectories @ (liveWorktrees |> List.map (fun (_, _, path) -> path))

                let invalidExtraDirs =
                    candidates
                    |> List.tryPick (fun (session, _, _, workspace) ->
                        match checkMigratedExtraDirs protectedPaths workspace session with
                        | Error reason -> Some reason
                        | Ok() -> None)

                match invalidExtraDirs with
                | Some reason -> Error $"Cannot migrate extra directories. {reason}"
                | None ->
                    Ok
                        {
                            oldDirectory = oldDirectory
                            newDirectory = newDirectory
                            sessions = matchedSessions
                        }

    let apply (tx: SqliteTransaction) (expected: StoreMigrationPlan) protectedDirectories =
        match plan tx expected.oldDirectory expected.newDirectory protectedDirectories with
        | Error reason -> Error reason
        | Ok current when current <> expected -> Error "The workspace migration plan changed. Run migration again."
        | Ok current ->
            for session in current.sessions do
                let (SessionId id) = session.id

                let fields =
                    [
                        "@extraDirs", box (StoreJson.encodeExtraDirs session.newExtraDirs)
                        "@id", box id
                    ]

                let changed =
                    match session.workspace with
                    | Some(_, path) ->
                        execute
                            tx
                            "UPDATE sessions SET workspace_path=@path, extra_dirs=@extraDirs WHERE id=@id;"
                            (("@path", box path) :: fields)
                    | None -> execute tx "UPDATE sessions SET extra_dirs=@extraDirs WHERE id=@id;" fields

                if changed <> 1 then
                    raise (InvalidDataException $"Session '{id}' changed unexpectedly during migration.")

            Ok()

[<AutoOpen>]
module internal StoreMigrationExtensions =
    let private withExclusiveStoreLock directory dryRun action =
        let fullDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath directory)

        match pathStatus fullDirectory with
        | None -> Error "There is no galatea.sqlite store to migrate."
        | Some entry when int entry.mode &&& 0xf000 <> 0x4000 ->
            Error "The store directory must be a regular directory without links."
        | Some _ ->
            if not (Galatea.HostPaths.hasDatabase fullDirectory) then
                Error "There is no galatea.sqlite store to migrate."
            else
                StoreInspection.requireDatabase (Path.Combine(fullDirectory, "galatea.sqlite"))

                if dryRun then
                    let flags = openFlags ()
                    let fd = openat (-1, fullDirectory, flags.openDirectory ||| flags.noFollow)

                    if fd < 0 then
                        failIo "open store directory" (System.Runtime.InteropServices.Marshal.GetLastPInvokeError())

                    use root = new Microsoft.Win32.SafeHandles.SafeFileHandle(nativeint fd, true)

                    BackupFiles.withSourceLock root "The store opened while inspecting it." (fun _ checkLock ->
                        let result = action fullDirectory
                        checkLock ()
                        result)
                else
                    let lockPath = Path.Combine(fullDirectory, "store.lock")
                    use _held = openLock lockPath StoreLockMode.Exclusive false
                    action fullDirectory

    let private emptyError = "An empty database cannot be migrated."

    type Store with
        /// Offline workspace path migration under the exclusive store lock.
        /// Lets the caller prepare workspace files and roll them back if committing the plan fails.
        static member internal MigrateWorkspace
            (
                directory: string,
                oldDirectory: string,
                newDirectory: string,
                dryRun: bool,
                migrateFiles: StoreMigrationPlan -> (unit -> Result<unit, string>) -> Result<'T, string>,
                ?cwd: string,
                ?protectedDirectories: string list
            ) : Result<StoreMigrationPlan * 'T, string> =
            try
                let baseDir = defaultArg cwd (Directory.GetCurrentDirectory())
                let protectedDirectories = defaultArg protectedDirectories []

                match StoreMigration.resolveDirectories baseDir oldDirectory newDirectory with
                | Error reason -> Error reason
                | Ok(resolvedOld, resolvedNew) ->
                    withExclusiveStoreLock directory dryRun (fun storeDir ->
                        let planned =
                            StoreInspection.inspect storeDir StoreInspection.Locked (fun tx ->
                                StoreInspection.validate (Some emptyError) tx
                                StoreMigration.plan tx resolvedOld resolvedNew protectedDirectories)

                        match planned with
                        | Error reason -> Error reason
                        | Ok plan ->
                            let checkSharedMemory () =
                                StoreInspection.regularFileExists (Path.Combine(storeDir, "galatea.sqlite-shm"))
                                |> ignore

                            let shouldCommit = not dryRun && not plan.sessions.IsEmpty

                            if shouldCommit then
                                checkSharedMemory ()

                            let commit () =
                                if not shouldCommit then
                                    Ok()
                                else
                                    checkSharedMemory ()
                                    use connection = connect storeDir SqliteOpenMode.ReadWrite
                                    connection.Open()
                                    use pragmas = connection.CreateCommand()

                                    pragmas.CommandText <-
                                        "PRAGMA busy_timeout = 10000; PRAGMA synchronous = FULL; PRAGMA foreign_keys = ON;"

                                    pragmas.ExecuteNonQuery() |> ignore

                                    transact connection false Result.isOk (fun tx ->
                                        if StoreInspection.isEmptyDatabase tx then
                                            raise (InvalidDataException emptyError)

                                        StoreMigration.apply tx plan protectedDirectories)

                            migrateFiles plan commit |> Result.map (fun files -> plan, files))
            with
            | :? InvalidDataException
            | :? System.Text.Json.JsonException
            | :? SqliteException
            | :? UnauthorizedAccessException
            | :? IOException
            | :? ArgumentException
            | :? NotSupportedException as failure -> Error failure.Message
