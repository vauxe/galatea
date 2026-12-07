namespace Galatea.Agent

open System
open System.IO
open Microsoft.Data.Sqlite
open StoreSql

type internal MigratedSession =
    {
        id: SessionId
        selector: string option
        oldPath: string
        newPath: string
    }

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

    let isUnderDirectory (directory: string) (candidate: string) =
        let normalized = Path.TrimEndingDirectorySeparator candidate

        String.Equals(normalized, directory, StringComparison.Ordinal)
        || (normalized.Length > directory.Length
            && normalized.StartsWith(directory, StringComparison.Ordinal)
            && normalized[directory.Length] = Path.DirectorySeparatorChar)

    let tryRemapPath (oldDirectory: string) (newDirectory: string) (storedPath: string) =
        let normalized = Path.TrimEndingDirectorySeparator storedPath

        if String.Equals(normalized, oldDirectory, StringComparison.Ordinal) then
            Some newDirectory
        elif
            normalized.Length > oldDirectory.Length
            && normalized.StartsWith(oldDirectory, StringComparison.Ordinal)
            && normalized[oldDirectory.Length] = Path.DirectorySeparatorChar
        then
            Some(newDirectory + normalized.Substring oldDirectory.Length)
        else
            None

    let formatSessionIdentity (SessionId id) (selector: string option) =
        match selector with
        | Some sel when sel <> id -> $"{sel} ({id})"
        | _ -> id

    let plan (tx: SqliteTransaction) (oldDirectory: string) (newDirectory: string) =
        let candidates =
            query
                tx
                """SELECT s.id,
                          s.selector,
                          s.workspace_path,
                          s.needs_recovery,
                          EXISTS (SELECT 1 FROM tasks t WHERE t.session_id = s.id AND t.done = 0)
                   FROM sessions s
                   WHERE s.workspace_path IS NOT NULL
                   ORDER BY s.created_at, s.id;"""
                []
                (fun reader ->
                    SessionId(reader.GetString 0),
                    text reader 1,
                    reader.GetString 2,
                    reader.GetInt64 3 <> 0L,
                    reader.GetInt64 4 <> 0L)
            |> List.choose (fun (id, selector, workspacePath, needsRecovery, hasUnfinishedTasks) ->
                tryRemapPath oldDirectory newDirectory workspacePath
                |> Option.map (fun newPath ->
                    {
                        id = id
                        selector = selector
                        oldPath = Path.TrimEndingDirectorySeparator workspacePath
                        newPath = newPath
                    },
                    needsRecovery,
                    hasUnfinishedTasks))

        let unsettled =
            candidates
            |> List.choose (fun (session, needsRecovery, hasUnfinishedTasks) ->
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
                if isUnderDirectory oldDirectory repoRoot then
                    Some id
                else
                    None)

        let matchedSessions = candidates |> List.map (fun (session, _, _) -> session)

        let targetPaths =
            newDirectory :: (matchedSessions |> List.map _.newPath) |> List.distinct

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
                Ok
                    {
                        oldDirectory = oldDirectory
                        newDirectory = newDirectory
                        sessions = matchedSessions
                    }

    let apply (tx: SqliteTransaction) (expected: StoreMigrationPlan) =
        match plan tx expected.oldDirectory expected.newDirectory with
        | Error reason -> Error reason
        | Ok current when current <> expected -> Error "The workspace migration plan changed. Run migration again."
        | Ok current ->
            for session in current.sessions do
                let (SessionId id) = session.id

                let changed =
                    execute
                        tx
                        "UPDATE sessions SET workspace_path = @path WHERE id = @id AND workspace_path IS NOT NULL;"
                        [ "@path", box session.newPath; "@id", box id ]

                if changed <> 1 then
                    raise (InvalidDataException $"Session '{id}' changed unexpectedly during migration.")

            Ok()
