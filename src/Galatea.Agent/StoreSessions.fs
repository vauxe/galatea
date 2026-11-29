namespace Galatea.Agent

open System
open System.IO
open Microsoft.Data.Sqlite
open StoreSql

module internal StoreSessions =
    let readSession (reader: SqliteDataReader) : Session =
        let id = SessionId(reader.GetString 0)
        let root = SessionId(reader.GetString 2)
        let selector = text reader 10
        let writable = reader.GetInt64 11

        let lineage =
            match text reader 1 with
            | None when root = id && writable = 0L -> SessionLineage.Root selector
            | Some parent when selector.IsNone && root <> id && (writable = 0L || writable = 1L) ->
                SessionLineage.Child(SessionId parent, root, writable = 1L)
            | _ -> raise (InvalidDataException "Invalid stored Session lineage.")

        { id = id
          lineage = lineage
          title = text reader 3
          head = text reader 4 |> Option.map MessageId
          settings = Json.read<Settings> (reader.GetString 5)
          spent = Json.read<Usage> (reader.GetString 6)
          budget = integer reader 7
          closed = reader.GetInt64 8 <> 0L
          createdAt = ofUnix (reader.GetInt64 9) }

    let sessionColumns =
        "id, parent_id, root_id, title, head_id, settings, spent, budget, closed, created_at, selector, workspace_write"

    let sessionIn transaction (SessionId id) =
        query transaction $"SELECT %s{sessionColumns} FROM sessions WHERE id = @id;" [ "@id", box id ] readSession
        |> List.tryHead

    let sessionsIn transaction =
        query transaction $"SELECT %s{sessionColumns} FROM sessions ORDER BY created_at;" [] readSession

    let inputPartsPath = "$." + nameof MessageBody.Input + "[1]"

    let previewColumn =
        """(SELECT json_extract(body, @parts) FROM messages WHERE id = coalesce(
                sessions.first_user_id,
                (SELECT id FROM messages WHERE session_id = sessions.id AND queued > 0 AND queued = 1
                 AND kind = 'user' ORDER BY seq LIMIT 1)))"""

    let readSummaryRow (reader: SqliteDataReader) =
        readSession reader, ofUnix (reader.GetInt64 12), (text reader 13 |> Option.map Json.read<Part list>)

    let metadata unfinishedTasks (session, lastActivityAt, firstUserParts) : SessionSummaryRecord =
        { session = session
          firstUserParts = firstUserParts
          lastActivityAt = lastActivityAt
          unfinishedTasks = unfinishedTasks }

    let createSession
        (deleting: System.Collections.Generic.HashSet<SessionId>)
        transaction
        settings
        parent
        title
        now
        chosenId
        selector
        workspaceWrite
        budget
        =
        let root =
            match parent with
            | None -> Ok None
            | Some _ when Option.isSome selector -> Error "Only a root Session can have a selector."
            | Some parentId ->
                match sessionIn transaction parentId with
                | Some parentSession -> Ok(Some parentSession.root)
                | None -> Error "The parent Session does not exist."

        let chosen =
            match chosenId with
            | None -> Ok(newId ())
            | Some(SessionId chosen) when
                String.IsNullOrWhiteSpace chosen
                || chosen.Length > 128
                || chosen.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                || chosen.StartsWith(".", StringComparison.Ordinal)
                ->
                Error "A Session ID must be a plain file name."
            | Some(SessionId chosen) when
                deleting.Contains(SessionId chosen)
                || (sessionIn transaction (SessionId chosen)).IsSome
                ->
                Error "A Session with that ID already exists."
            | Some(SessionId chosen) -> Ok chosen

        root
        |> Result.bind (fun root -> chosen |> Result.map (fun id -> root, id))
        |> Result.map (fun (root, id) ->

            execute
                transaction
                "INSERT INTO sessions(id, parent_id, root_id, title, selector, settings, spent, budget, created_at, last_activity_at, workspace_write) VALUES (@id, @parent, @root, @title, @selector, @settings, @spent, @budget, @at, @at, @workspaceWrite);"
                [ "@id", box id
                  "@parent", optional (parent |> Option.map (fun (SessionId p) -> p))
                  "@root", box (root |> Option.map (fun (SessionId r) -> r) |> Option.defaultValue id)
                  "@title", optional title
                  "@selector", optional selector
                  "@settings", box (Json.write settings)
                  "@spent", box (Json.write Usage.zero)
                  "@budget", optional budget
                  "@workspaceWrite", box (if workspaceWrite then 1L else 0L)
                  "@at", box (toUnix now) ]
            |> ignore

            sessionIn transaction (SessionId id) |> Option.get)
