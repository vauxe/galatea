namespace Galatea.Agent

open Galatea.Core
open System
open System.IO
open Microsoft.Data.Sqlite

module internal StoreSql =
    let newId () = Guid.NewGuid().ToString("N")

    let toUnix (time: DateTimeOffset) = time.ToUnixTimeMilliseconds()

    let ofUnix (value: int64) =
        try
            DateTimeOffset.FromUnixTimeMilliseconds value
        with :? ArgumentOutOfRangeException as error ->
            raise (InvalidDataException("Invalid stored timestamp.", error))

    let parameter (command: SqliteCommand) (name: string) (value: objnull) =
        command.Parameters.AddWithValue(name, value) |> ignore

    let optional (value: 'T option) : objnull =
        match value with
        | Some v -> box v
        | None -> box DBNull.Value

    let inline private withCommand (transaction: SqliteTransaction) sql (parameters: (string * objnull) list) action =
        use command = new SqliteCommand(sql, transaction.Connection, transaction)

        for name, value in parameters do
            parameter command name value

        action command

    let execute transaction sql parameters =
        withCommand transaction sql parameters _.ExecuteNonQuery()

    let hasRow transaction sql parameters =
        withCommand transaction sql parameters (fun command ->
            use reader = command.ExecuteReader()
            reader.Read())

    let query transaction sql parameters (read: SqliteDataReader -> 'T) =
        withCommand transaction sql parameters (fun command ->
            use reader = command.ExecuteReader()

            [
                while reader.Read() do
                    yield read reader
            ])

    let readSchemaVersion tx =
        query tx "PRAGMA user_version" [] (fun row -> row.GetInt64 0) |> List.exactlyOne

    let text (reader: SqliteDataReader) (index: int) =
        if reader.IsDBNull index then
            None
        else
            Some(reader.GetString index)

    let integer (reader: SqliteDataReader) (index: int) =
        if reader.IsDBNull index then
            None
        else
            Some(reader.GetInt64 index)

    let private connectionString source mode =
        SqliteConnectionStringBuilder(DataSource = source, Mode = mode, Pooling = false)

    let connect directory mode =
        let builder = connectionString (Path.Combine(directory, "galatea.sqlite")) mode
        builder.DefaultTimeout <- 10
        new SqliteConnection(builder.ToString())

    let transact (connection: SqliteConnection) deferred shouldCommit (body: SqliteTransaction -> 'T) =
        use transaction = connection.BeginTransaction(deferred = deferred)
        let result = body transaction

        if shouldCommit result then
            transaction.Commit()

        result

    let inspectDatabase source mode action =
        use connection = new SqliteConnection((connectionString source mode).ToString())
        connection.Open()
        transact connection true (fun _ -> false) action

module internal StoreWorktrees =
    open StoreSql

    let key =
        function
        | WorktreeState.Creating -> "creating"
        | WorktreeState.Active -> "active"
        | WorktreeState.Sealed -> "sealed"
        | WorktreeState.Reclaimed -> "reclaimed"
        | WorktreeState.ReclaimPending -> "reclaim_pending"

    let private state =
        function
        | "creating" -> WorktreeState.Creating
        | "active" -> WorktreeState.Active
        | "sealed" -> WorktreeState.Sealed
        | "reclaimed" -> WorktreeState.Reclaimed
        | "reclaim_pending" -> WorktreeState.ReclaimPending
        | value -> raise (InvalidDataException $"Invalid worktree state '%s{value}'.")

    let read (r: SqliteDataReader) =
        {
            id = r.GetString 0
            ownerSession = text r 1 |> Option.map SessionId
            repoRoot = r.GetString 2
            path = r.GetString 3
            baseCommit = r.GetString 4
            state = state (r.GetString 5)
            diffSummary = text r 6
            createdAt = ofUnix (r.GetInt64 7)
            updatedAt = ofUnix (r.GetInt64 8)
        }

    let select =
        "SELECT id,owner_session_id,repo_root,path,base_commit,state,diff_summary,created_at,updated_at FROM worktrees"

    let get tx id =
        query tx (select + " WHERE id=@id") [ "@id", box id ] read |> List.tryHead

    let activeCount tx =
        query tx "SELECT count(*) FROM worktrees WHERE state IN ('creating','active')" [] (fun r -> r.GetInt32 0)
        |> List.exactlyOne

    let activeLimitError limit =
        $"Active managed worktree limit reached (%d{limit}). Close finished child Sessions with agent_manage(close) or reclaim unused worktrees before creating another."

    let overlaps first second =
        Permissions.within first second || Permissions.within second first

    let protectsOverlap first second =
        Galatea.HostPaths.protects first second
        || Galatea.HostPaths.protects second first

    let livePaths tx =
        query tx "SELECT path FROM worktrees WHERE state <> 'reclaimed' ORDER BY id" [] (fun r -> r.GetString 0)

    let checkExtraPaths overlap paths (extraDirs: ExtraDir list) =
        match
            extraDirs
            |> List.tryFind (fun directory -> List.exists (overlap directory.path) paths)
        with
        | Some directory -> Error $"Extra directory '{directory.path}' overlaps a managed worktree."
        | None -> Ok()

    let checkExtraDirs tx extraDirs =
        if List.isEmpty extraDirs then
            Ok()
        else
            checkExtraPaths protectsOverlap (livePaths tx) extraDirs

    let checkStoredExtraDirs paths extraDirs =
        let overlaps first second =
            ExtraDir.containsPath first second || ExtraDir.containsPath second first

        checkExtraPaths overlaps paths extraDirs

    let openBorrowers tx worktreeId excludeSessions =
        query
            tx
            """SELECT s.id FROM worktrees w JOIN sessions s ON s.worktree_id=w.id
               WHERE w.id=@id AND s.closed=0 AND s.workspace_access='read_only' AND s.id IS NOT w.owner_session_id
               UNION
               SELECT s.id FROM worktrees w JOIN sessions s ON s.workspace_path IS NOT NULL
               WHERE w.id=@id AND s.closed=0 AND s.id IS NOT w.owner_session_id
                 AND workspace_overlaps(s.workspace_path,w.path)
               UNION
               SELECT s.id FROM worktrees w JOIN sessions s ON s.extra_dirs <> '[]'
               WHERE w.id=@id AND s.closed=0 AND s.id IS NOT w.owner_session_id
                 AND EXISTS(SELECT 1 FROM json_each(s.extra_dirs) d
                            WHERE workspace_protects_overlap(d.value ->> 'path',w.path))"""
            [ "@id", box worktreeId ]
            (fun r -> SessionId(r.GetString 0))
        |> List.filter (fun id -> not (Set.contains id excludeSessions))

    let hasOpenWorktreeBorrowers tx id excluded =
        openBorrowers tx id excluded |> List.isEmpty |> not

    let checkPath tx candidate =
        if livePaths tx |> List.exists (overlaps candidate) then
            Error "Managed worktree paths overlap."
        else
            Ok()

    let checkDirectory tx workspace =
        match workspace with
        | Workspace.Dir(path, WorkspaceAccess.ReadWrite) -> checkPath tx path
        | Workspace.Dir(path, WorkspaceAccess.ReadOnly) ->
            let blocked =
                query
                    tx
                    """SELECT state FROM worktrees WHERE workspace_overlaps(@path,path)
                       AND (state='reclaim_pending' OR (owner_session_id IS NULL AND state IN ('creating','active')))
                       LIMIT 1"""
                    [ "@path", box path ]
                    (fun r -> state (r.GetString 0))

            match blocked with
            | [] -> Ok()
            | WorktreeState.ReclaimPending :: _ -> Error "The directory overlaps a worktree being reclaimed."
            | _ -> Error "The directory overlaps a worktree being created."
        | Workspace.Worktree(wt, WorkspaceAccess.ReadOnly) ->
            get tx wt.id
            |> Workspace.reviewMount "The requested worktree is unavailable."
            |> Result.bind (fun mount ->
                if workspace = mount then
                    Ok()
                else
                    Error "The worktree reference has changed.")
        | Workspace.Worktree(wt, WorkspaceAccess.ReadWrite) ->
            match get tx wt.id with
            | Some row when
                row.state = WorktreeState.Active
                && row.ownerSession.IsNone
                && row.reference = wt
                ->
                Ok()
            | _ -> Error "An unclaimed active worktree is required."
        | Workspace.None -> Ok()

    let register tx (wt: WorktreeRef) owner now =
        checkPath tx wt.path
        |> Result.bind (fun () ->
            let overlapsExtraDir =
                hasRow
                    tx
                    """SELECT 1 FROM sessions s, json_each(s.extra_dirs) d WHERE s.closed=0 AND s.extra_dirs <> '[]'
                       AND workspace_protects_overlap(d.value ->> 'path',@path) LIMIT 1"""
                    [ "@path", box wt.path ]

            if overlapsExtraDir then
                Error "An open Session extra directory overlaps the managed worktree."
            else
                Ok())
        |> Result.bind (fun () ->
            let count =
                execute
                    tx
                    """INSERT INTO worktrees(id,owner_session_id,repo_root,path,base_commit,state,created_at,updated_at)
                               VALUES(@id,@owner,@repo,@path,@base,'creating',@now,@now) ON CONFLICT DO NOTHING"""
                    [
                        "@id", box wt.id
                        "@owner", optional (owner |> Option.map (fun (SessionId id) -> id))
                        "@repo", box wt.repoRoot
                        "@path", box wt.path
                        "@base", box wt.baseCommit
                        "@now", box (toUnix now)
                    ]

            if count = 1 then
                Ok()
            else
                Error "The worktree is already registered.")

    let change tx id expected next summary now =
        let changed =
            execute
                tx
                "UPDATE worktrees SET state=@next,diff_summary=CASE WHEN @next='sealed' THEN @summary ELSE diff_summary END,updated_at=@now WHERE id=@id AND state=@expected"
                [
                    "@id", box id
                    "@expected", box (key expected)
                    "@next", box (key next)
                    "@summary", optional (summary: string option)
                    "@now", box (toUnix now)
                ]

        if changed = 1 then
            Ok()
        else
            Error "The worktree state changed or the worktree is unavailable."

    let removeUnowned tx id =
        let eligible =
            """id=@id AND owner_session_id IS NULL AND state IN ('reclaim_pending', 'reclaimed')
               AND NOT EXISTS(SELECT 1 FROM sessions WHERE worktree_id=@id AND closed=0)"""

        // Closed borrowers keep the path in history after the managed registration is deleted.
        execute
            tx
            ($"""UPDATE sessions SET worktree_id=NULL, workspace_access='read_only',
                       workspace_path=(SELECT path FROM worktrees WHERE id=@id)
                   WHERE worktree_id=@id AND closed=1 AND EXISTS(SELECT 1 FROM worktrees WHERE {eligible});""")
            [ "@id", box id ]
        |> ignore

        execute tx ("DELETE FROM worktrees WHERE " + eligible) [ "@id", box id ] = 1

    let claim tx (SessionId session) (wt: WorktreeRef) now =
        let changed =
            execute
                tx
                """UPDATE worktrees SET owner_session_id=@owner,updated_at=@now
                            WHERE id=@id AND repo_root=@repo AND path=@path AND base_commit=@base AND state='active' AND owner_session_id IS NULL"""
                [
                    "@owner", box session
                    "@now", box (toUnix now)
                    "@id", box wt.id
                    "@repo", box wt.repoRoot
                    "@path", box wt.path
                    "@base", box wt.baseCommit
                ]

        if changed = 1 then
            Ok()
        else
            Error "An unclaimed active worktree is required."
