namespace Galatea.Agent

open System
open System.Buffers
open System.IO
open Microsoft.Data.Sqlite
open StoreSql

module internal StoreSessions =
    let private invalidFileNameCharacters =
        SearchValues.Create(ReadOnlySpan(Path.GetInvalidFileNameChars()))

    let validSessionId (id: string) =
        not (String.IsNullOrWhiteSpace id)
        && id.Length <= 128
        && id[0] <> '.'
        && not (id.AsSpan().ContainsAny invalidFileNameCharacters)

    let sessionSettings parent (settings: Settings) =
        if Option.isSome parent then
            { settings with
                tools = Set.difference settings.tools BuiltInTool.rootOnly
            }
        else
            settings

    let workspaceParameters workspace =
        let tree, directory, access =
            match workspace with
            | Workspace.None -> None, None, None
            | Workspace.Dir(path, access) -> None, Some path, Some access
            | Workspace.Worktree(tree, access) -> Some tree.id, None, Some access

        [
            "@worktree", optional tree
            "@directory", optional directory
            "@access", optional (access |> Option.map _.key)
        ]

    let validateExtraDirs validate parent workspace extraDirs =
        if Option.isSome parent && not (List.isEmpty extraDirs) then
            Error "Child Sessions cannot mount extra directories."
        else
            validate workspace extraDirs

    let readSession (reader: SqliteDataReader) : Session =
        let id = SessionId(reader.GetString 0)
        let parent = text reader 1 |> Option.map SessionId
        let root = SessionId(reader.GetString 2)
        let selector = text reader 10
        let origin = text reader 11 |> Option.map MessageId

        let lineage =
            match parent, origin with
            | None, None when root = id -> SessionLineage.Root selector
            | Some parent, Some turn when selector.IsNone && root <> id && root = parent ->
                SessionLineage.Child(parent, turn)
            | _ -> raise (InvalidDataException "Invalid stored Session lineage.")

        let workspace =
            match text reader 14, text reader 15, text reader 16 with
            | None, None, None -> Workspace.None
            | None, Some path, Some access -> Workspace.Dir(path, StoreJson.readWorkspaceAccess access)
            | Some tree, None, Some access ->
                Workspace.Worktree(
                    {
                        id = tree
                        repoRoot = reader.GetString 17
                        path = reader.GetString 18
                        baseCommit = reader.GetString 19
                    },
                    StoreJson.readWorkspaceAccess access
                )
            | _ -> raise (InvalidDataException "Invalid stored Session workspace.")

        let extraDirs =
            try
                StoreJson.decodeExtraDirs (reader.GetString 20)
            with :? System.Text.Json.JsonException as error ->
                raise (InvalidDataException("Invalid stored Session extra directories.", error))

        validateExtraDirs ExtraDir.validateStored parent workspace extraDirs
        |> Result.defaultWith (fun reason -> raise (InvalidDataException reason))

        {
            id = id
            lineage = lineage
            title = text reader 3
            head = text reader 4 |> Option.map MessageId
            settings =
                StoreJson.decodeSettings workspace extraDirs (reader.GetString 5)
                |> sessionSettings parent
            spent = StoreJson.decodeUsage (reader.GetString 6)
            budget = integer reader 7
            autoClose = reader.GetBoolean 12
            activatedTools = StoreJson.readStrings (reader.GetString 13) |> Set.ofList
            closed = reader.GetInt64 8 <> 0L
            createdAt = ofUnix (reader.GetInt64 9)
        }

    let sessionColumns =
        """id, parent_id, root_id, title, head_id, settings, spent, budget, closed, created_at, selector, origin_turn_id, auto_close, activated_tools,
           worktree_id, workspace_path, workspace_access,
           (SELECT repo_root FROM worktrees WHERE id=sessions.worktree_id),
           (SELECT path FROM worktrees WHERE id=sessions.worktree_id),
           (SELECT base_commit FROM worktrees WHERE id=sessions.worktree_id),
           extra_dirs"""

    [<Literal>]
    let sessionColumnCount = 21

    let workspaceDirectory =
        "coalesce(workspace_path,(SELECT path FROM worktrees WHERE id=sessions.worktree_id))"

    let sessionIn transaction (SessionId id) =
        query transaction $"SELECT %s{sessionColumns} FROM sessions WHERE id = @id;" [ "@id", box id ] readSession
        |> List.tryHead

    let closeSession tx (SessionId id as session) now retainReport =
        StoreRuns.finishPrivate tx session
        // Auto-close retains the final receipt until its checkout has finished sealing.
        execute
            tx
            """UPDATE messages SET report_to=NULL WHERE report_to=@id OR
                      (session_id=@id AND report_to IS NOT NULL AND (queued=1 OR @retain=0))"""
            [ "@id", box id; "@retain", box retainReport ]
        |> ignore

        execute
            tx
            """UPDATE messages SET queued=0,run_state=CASE WHEN run_state='active' THEN 'interrupted' ELSE 'cancelled' END
               WHERE session_id=@id AND run_state IN ('active','queued','held')"""
            [ "@id", box id ]
        |> ignore

        execute tx "UPDATE messages SET queued=0 WHERE session_id=@id AND queued=1" [ "@id", box id ]
        |> ignore

        execute
            tx
            """UPDATE sessions SET closed=1,
                      parent_reported_id=CASE WHEN parent_id IS NOT NULL AND @retain=0 THEN head_id ELSE parent_reported_id END
                      WHERE id=@id"""
            [ "@id", box id; "@retain", box retainReport ]
        |> ignore

        execute
            tx
            "UPDATE worktrees SET state='sealed',updated_at=@now WHERE owner_session_id=@id AND state IN ('active','creating')"
            [ "@id", box id; "@now", box (toUnix now) ]
        |> ignore

    let sessionsIn transaction =
        query transaction $"SELECT %s{sessionColumns} FROM sessions ORDER BY created_at;" [] readSession

    let inputPartsPath = "$." + nameof MessageBody.Input + "[1]"

    let previewIdColumn =
        """coalesce(sessions.first_user_id,
             (SELECT id FROM messages WHERE session_id=sessions.id AND queued=1 AND first_user_id=id ORDER BY seq LIMIT 1))"""

    let previewColumn =
        $"(SELECT json_extract(body, @parts) FROM messages WHERE id={previewIdColumn})"

    let previewPartsIn transaction (MessageId id) =
        query
            transaction
            "SELECT json_extract(body, @parts) FROM messages WHERE id = @id;"
            [ "@id", box id; "@parts", box inputPartsPath ]
            (fun reader -> text reader 0 |> Option.map StoreJson.readParts)
        |> List.tryHead

    let todoColumn head =
        $"(SELECT result.body FROM messages tip JOIN messages result ON result.id = tip.last_todo_id WHERE tip.id = %s{head})"

    let readTodos =
        Option.map (fun body ->
            match StoreJson.decodeBody body |> StoredTodo.ofBody with
            | Some items -> items
            | None -> raise (InvalidDataException "Invalid stored todo pointer."))

    let todosAtIn transaction head =
        head
        |> Option.bind (fun (MessageId id) ->
            let column = todoColumn "@head"

            query transaction $"SELECT %s{column};" [ "@head", box id ] (fun reader -> text reader 0)
            |> List.exactlyOne
            |> readTodos)

    let readSummaryRow (reader: SqliteDataReader) : SessionSummaryRecord =
        {
            session = readSession reader
            firstUserParts = text reader (sessionColumnCount + 1) |> Option.map StoreJson.readParts
            lastActivityAt = ofUnix (reader.GetInt64 sessionColumnCount)
            unfinishedTasks = []
            todos = text reader (sessionColumnCount + 2) |> readTodos
        }

    let createSession
        transaction
        settings
        lineage
        (title: string option)
        now
        chosenId
        (budget: int64 option)
        (autoClose: bool)
        activatedTools
        =
        let parent, selector, origin =
            match lineage with
            | SessionLineage.Root selector -> None, selector, None
            | SessionLineage.Child(parent, origin) -> Some parent, None, Some origin

        let root =
            match lineage with
            | SessionLineage.Root _ -> Ok None
            | SessionLineage.Child((SessionId sid as parentId), MessageId turn) ->
                let attached =
                    hasRow
                        transaction
                        "SELECT 1 FROM messages WHERE session_id=@session AND id=@id AND queued=0"
                        [ "@session", box sid; "@id", box turn ]

                match sessionIn transaction parentId with
                | Some parentSession when parentSession.parent.IsSome -> Error "Only a Root Session can create a child."
                | Some parentSession when not parentSession.closed && attached -> Ok(Some parentId)
                | Some _ -> Error "The child requires an open parent and an attached origin turn."
                | None -> Error "The parent Session does not exist."

        let chosen =
            match chosenId with
            | None -> Ok(newId ())
            | Some(SessionId chosen) when not (validSessionId chosen) -> Error "A Session ID must be a plain file name."
            | Some(SessionId chosen) -> Ok chosen

        validateExtraDirs ExtraDir.validate parent settings.workspace settings.extraDirs
        |> Result.bind (fun () -> StoreWorktrees.checkDirectory transaction settings.workspace)
        |> Result.bind (fun () -> StoreWorktrees.checkExtraDirs transaction settings.extraDirs)
        |> Result.bind (fun () -> root)
        |> Result.bind (fun root ->
            chosen
            |> Result.bind (fun id ->
                if (sessionIn transaction (SessionId id)).IsSome then
                    Error "A Session with that ID already exists."
                elif hasRow transaction "SELECT 1 FROM session_cleanup WHERE id=@id;" [ "@id", box id ] then
                    Error "A Session directory with that ID is pending cleanup."
                else
                    Ok(root, id)))
        |> Result.map (fun (root, id) ->

            execute
                transaction
                """INSERT INTO sessions(id, parent_id, root_id, title, selector, settings, worktree_id, workspace_path,
                                        workspace_access, extra_dirs, spent, budget, created_at, last_activity_at,
                                        origin_turn_id, auto_close, activated_tools)
                   VALUES (@id, @parent, @root, @title, @selector, @settings, @worktree, @directory, @access,
                           @extraDirs, @spent, @budget, @at, @at, @origin, @autoClose, @activated);"""
                (workspaceParameters settings.workspace
                 @ [
                     "@id", box id
                     "@parent", optional (parent |> Option.map (fun (SessionId p) -> p))
                     "@root", box (root |> Option.map (fun (SessionId r) -> r) |> Option.defaultValue id)
                     "@title", optional title
                     "@selector", optional selector
                     "@settings", box (StoreJson.encodeSettings (sessionSettings parent settings))
                     "@extraDirs", box (StoreJson.encodeExtraDirs settings.extraDirs)
                     "@spent", box (StoreJson.encodeUsage Usage.zero)
                     "@budget", optional budget
                     "@activated", box (StoreJson.strings (Set.toList activatedTools))
                     "@autoClose", box autoClose
                     "@origin", optional (origin |> Option.map (fun (MessageId id) -> id))
                     "@at", box (toUnix now)
                 ])
            |> ignore

            sessionIn transaction (SessionId id) |> Option.get)
        |> Result.bind (fun child ->
            match Workspace.ownedWorktree settings.workspace with
            | Some wt -> StoreWorktrees.claim transaction child.id wt now |> Result.map (fun () -> child)
            | None -> Ok child)

    let deletedSessionDirectories transaction =
        query
            transaction
            "SELECT c.id, s.id IS NOT NULL FROM session_cleanup c LEFT JOIN sessions s ON s.id=c.id ORDER BY c.id;"
            []
            (fun row ->
                let id = row.GetString 0

                if not (validSessionId id) || row.GetBoolean 1 then
                    raise (InvalidDataException "Invalid queued Session directory cleanup.")

                id)
