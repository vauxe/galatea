namespace Galatea.Runtime

open System
open System.IO
open Galatea.Core
open StoreRecords

type RetentionReport =
    { retainedBytes: int64
      removedRecords: int
      removedContent: int
      budgetMet: bool }

[<AutoOpen>]
module RetentionStore =
    let private retainedBytes transaction =
        scalar
            transaction
            "SELECT COALESCE(SUM(size), 0) FROM (SELECT length(payload) AS size FROM entries UNION ALL SELECT COALESCE(length(payload), 0) + COALESCE(length(CAST(json_extract(metadata, '$.host_action') AS BLOB)), 0) + COALESCE(length(CAST(json_extract(metadata, '$.approval.rationale') AS BLOB)), 0) + COALESCE(length(CAST(json_extract(metadata, '$.tool_authority') AS BLOB)), 0) FROM calls UNION ALL SELECT length(payload) FROM observations);"
            []
        |> unbox<int64>

    type Store with
        member this.CleanHistory(maximumBytes: int64, maximumRecords: int) =
            this.WithContentLock(fun () ->
                try
                    let committed =
                        this.Transact(fun transaction ->
                            if maximumBytes < 0L || maximumRecords < 1 || maximumRecords > 1024 then
                                Dispatch.reject "Retention bounds are invalid."

                            // Closed Sessions no longer need a working context projection.
                            execute
                                transaction
                                "DELETE FROM session_context WHERE session_id IN (SELECT id FROM sessions WHERE ended = 1);"
                                []
                            |> ignore

                            execute
                                transaction
                                "DELETE FROM context_envelopes WHERE session_id IN (SELECT id FROM sessions WHERE ended = 1);"
                                []
                            |> ignore

                            let mutable retained = retainedBytes transaction

                            let candidates =
                                if retained <= maximumBytes then
                                    []
                                else
                                    query
                                        transaction
                                        """
                                        WITH RECURSIVE
                                        boundaries AS (
                                            SELECT s.id AS session_id, s.ended,
                                                CASE WHEN s.ended = 1 THEN 9223372036854775807 ELSE json_extract(i.metadata, '$.coveredThrough') END AS cut,
                                                CASE WHEN s.ended = 0 THEN i.id END AS summary
                                            FROM sessions s LEFT JOIN entries i ON i.session_id = s.id AND i.kind = 'summary'
                                            AND i.position = (SELECT MAX(latest.position) FROM entries latest WHERE latest.session_id = s.id AND latest.kind = 'summary')
                                            WHERE s.ended = 1 OR i.id IS NOT NULL
                                        ), protected(id) AS (
                                            SELECT id FROM calls WHERE state <> 'settled'
                                            UNION
                                            SELECT c.id FROM calls c JOIN sessions s ON s.id = c.session_id
                                            WHERE s.ended = 0 AND json_extract(c.metadata, '$.execution_call') = c.id
                                            AND (json_extract(c.metadata, '$.host_workspace') IS NOT NULL
                                            OR (json_extract(c.metadata, '$.host_action.workspace') IS NOT NULL AND json_extract(c.metadata, '$.host_action.launch') IS NULL))
                                            UNION
                                            SELECT c.id FROM calls c JOIN sessions s ON s.id = c.session_id
                                            WHERE s.ended = 0 AND c.cancelled = 0 AND c.position > COALESCE(json_extract(s.controls, '$.cancelPosition'), 0)
                                            AND json_extract(c.metadata, '$.tool_authority.taskScope') = 1
                                            AND json_extract(c.metadata, '$.authorization_source') IS NULL
                                            AND json_extract(c.metadata, '$.execution_call') = c.id
                                            UNION
                                            SELECT c.id FROM calls c JOIN sessions s ON s.id = c.session_id JOIN observations a ON a.id = c.id
                                            WHERE s.ended = 0 AND c.position > COALESCE(json_extract(s.controls, '$.cancelPosition'), 0)
                                            AND json_extract(c.metadata, '$.name') = @questionTool AND json_extract(c.metadata, '$.answer_entry') IS NULL
                                            AND json_extract(a.metadata, '$.outcome') = 'returned'
                                            UNION
                                            SELECT a.id FROM observations a JOIN session_context x ON x.observation_id = a.id
                                            UNION
                                            SELECT a.id FROM observations a JOIN context_envelopes x ON x.observation_id = a.id
                                            UNION
                                            SELECT execution_call FROM sessions WHERE execution_call IS NOT NULL AND report_input IS NULL
                                            UNION
                                            SELECT a.id FROM goals g JOIN observations a ON a.id = g.decision_id WHERE g.state IN ('active', 'waiting')
                                            UNION
                                            SELECT a.id FROM goals g JOIN calls c ON c.session_id = g.session_id AND c.goal_revision = g.revision
                                            JOIN observations a ON a.id = c.id WHERE g.state IN ('active', 'waiting') AND a.purpose = 'respond'
                                            AND a.position = (SELECT MAX(x.position) FROM observations x JOIN calls y ON y.id = x.id WHERE y.session_id = g.session_id AND y.goal_revision = g.revision AND x.purpose = 'respond' AND x.context_committed = 1)
                                            UNION
                                            SELECT assignment_call FROM sessions WHERE ended = 0 AND assignment_call IS NOT NULL
                                            UNION
                                            SELECT execution_call FROM sessions WHERE ended = 0 AND execution_call IS NOT NULL
                                            UNION
                                            SELECT a.id FROM sessions s JOIN calls c ON c.session_id = s.id JOIN observations a ON a.id = c.id
                                            WHERE s.assignment_call IS NOT NULL AND s.ended = 0 AND a.purpose = 'respond' AND a.context_committed = 1
                                            AND a.position = (SELECT MAX(x.position) FROM observations x JOIN calls y ON y.id = x.id WHERE y.session_id = s.id AND x.purpose = 'respond' AND x.context_committed = 1)
                                            UNION
                                            SELECT json_extract(metadata, '$.parent') FROM entries WHERE consumed_by IS NULL AND retired = 0
                                            UNION
                                            SELECT c.parent_id FROM calls c JOIN protected p ON c.id = p.id WHERE c.parent_id IS NOT NULL
                                            UNION
                                            SELECT COALESCE(json_extract(c.metadata, '$.host_launch'), json_extract(c.metadata, '$.host_action.launch')) FROM calls c JOIN protected p ON p.id = c.id
                                            WHERE COALESCE(json_extract(c.metadata, '$.host_launch'), json_extract(c.metadata, '$.host_action.launch')) IS NOT NULL
                                        ), candidates AS (
                                            SELECT 'input' AS kind, i.id, i.position, length(i.payload) AS size FROM entries i JOIN boundaries b ON b.session_id = i.session_id
                                            WHERE i.payload IS NOT NULL AND i.position <= b.cut AND (b.summary IS NULL OR i.id <> b.summary)
                                            AND (b.ended = 1 OR i.consumed_by IS NOT NULL OR i.retired = 1)
                                            AND NOT EXISTS (SELECT 1 FROM session_context x WHERE x.input_id = i.id)
                                            AND NOT EXISTS (SELECT 1 FROM goals g WHERE g.source_entry = i.id AND g.state IN ('active', 'waiting'))
                                            AND NOT EXISTS (SELECT 1 FROM protected p WHERE p.id = i.consumed_by OR p.id = json_extract(i.metadata, '$.parent'))
                                            UNION ALL
                                            SELECT 'call', c.id, c.position, COALESCE(length(c.payload), 0) + COALESCE(length(CAST(json_extract(c.metadata, '$.host_action') AS BLOB)), 0) + COALESCE(length(CAST(json_extract(c.metadata, '$.approval.rationale') AS BLOB)), 0) + COALESCE(length(CAST(json_extract(c.metadata, '$.tool_authority') AS BLOB)), 0) FROM calls c JOIN boundaries b ON b.session_id = c.session_id
                                            WHERE (c.payload IS NOT NULL OR json_extract(c.metadata, '$.host_action') IS NOT NULL OR length(CAST(json_extract(c.metadata, '$.approval.rationale') AS BLOB)) > 0 OR json_extract(c.metadata, '$.tool_authority') IS NOT NULL) AND c.position <= b.cut AND c.state = 'settled'
                                            AND NOT EXISTS (SELECT 1 FROM protected p WHERE p.id = c.id)
                                            UNION ALL
                                            SELECT 'observation', a.id, a.position, length(a.payload) FROM observations a JOIN calls c ON c.id = a.id JOIN boundaries b ON b.session_id = c.session_id
                                            WHERE a.payload IS NOT NULL AND a.position <= b.cut AND a.completed = 1
                                            AND NOT EXISTS (SELECT 1 FROM protected p WHERE p.id = c.id)
                                        ) SELECT kind, id, size FROM candidates ORDER BY position LIMIT @limit;
                                        """
                                        [ "@limit", box maximumRecords; "@questionTool", box UserQuestions.toolName ]
                                        (fun reader -> reader.GetString 0, reader.GetString 1, reader.GetInt64 2)

                            let mutable removed = 0

                            for kind, id, size in candidates do
                                if retained > maximumBytes then
                                    let sql =
                                        match kind with
                                        | "input" -> "UPDATE entries SET payload = NULL WHERE id = @id;"
                                        | "call" ->
                                            "UPDATE calls SET payload = NULL, metadata = CAST(CASE WHEN json_type(metadata, '$.approval') = 'object' THEN json_set(json_remove(metadata, '$.host_action', '$.tool_authority', '$.authorization_source'), '$.approval.rationale', '') ELSE json_remove(metadata, '$.host_action', '$.tool_authority', '$.authorization_source') END AS BLOB) WHERE id = @id;"
                                        | "observation" ->
                                            "UPDATE observations SET payload = NULL, purpose = NULL, context_committed = 0 WHERE id = @id;"
                                        | _ -> invalidOp "Unknown retained record kind."

                                    execute transaction sql [ "@id", box id ] |> ignore

                                    execute
                                        transaction
                                        "DELETE FROM record_content WHERE record_kind = @kind AND record_id = @id;"
                                        [ "@kind", box kind; "@id", box id ]
                                    |> ignore

                                    retained <- retained - size
                                    removed <- removed + 1

                            // Calls protect pending results. Capture scopes protect preparation;
                            // tokens protect drafts after preparation finishes.
                            let active =
                                scalar
                                    transaction
                                    "SELECT (SELECT COUNT(*) FROM calls WHERE state <> 'settled') + (SELECT COUNT(*) FROM entries i JOIN sessions s ON s.id = i.session_id WHERE i.consumed_by IS NULL AND i.retired = 0 AND i.useful = 1 AND s.ended = 0) + (SELECT COUNT(*) FROM sessions WHERE json_extract(controls, '$.compactRequested') = 1);"
                                    []
                                |> unbox<int64>

                            let deletions = System.Collections.Generic.HashSet<string>(StringComparer.Ordinal)

                            if not this.ContentCaptureActive && active = 0L then
                                let directory = Path.Combine(this.Directory, "content")

                                if
                                    Directory.Exists directory
                                    && File.GetAttributes(directory).HasFlag FileAttributes.ReparsePoint
                                then
                                    invalidOp "Content directory cannot be a link."

                                let unreferenced =
                                    query
                                        transaction
                                        "SELECT digest FROM content_objects o WHERE available = 1 AND digest NOT IN (SELECT value FROM json_each(@captures)) AND NOT EXISTS (SELECT 1 FROM record_content r WHERE r.digest = o.digest) ORDER BY position LIMIT @limit;"
                                        [ "@limit", box maximumRecords
                                          "@captures",
                                          box (System.Text.Json.JsonSerializer.Serialize this.PendingCaptureDigests) ]
                                        (fun reader -> reader.GetString 0)

                                for digest in unreferenced do
                                    // The identity remains; unavailable bytes are never reconstructed.
                                    execute
                                        transaction
                                        "UPDATE content_objects SET available = 0 WHERE digest = @digest;"
                                        [ "@digest", box digest ]
                                    |> ignore

                                    let digest =
                                        ContentDigest.tryParse digest
                                        |> Result.mapError _.Message
                                        |> Stored.corruptOnError
                                        |> ContentDigest.toText

                                    deletions.Add(Path.Combine(this.Directory, "content", digest)) |> ignore

                                if
                                    Directory.Exists directory
                                    && not (File.GetAttributes(directory).HasFlag FileAttributes.ReparsePoint)
                                then
                                    for path in this.NextContentFiles(maximumRecords - unreferenced.Length) do
                                        let name = Path.GetFileName path |> Option.ofObj |> Option.defaultValue ""

                                        let staging =
                                            name.Length = 33
                                            && name.StartsWith(".", StringComparison.Ordinal)
                                            && (match Guid.TryParseExact(name.Substring(1), "N") with
                                                | true, _ -> true
                                                | _ -> false)

                                        let digest = ContentDigest.tryParse name |> Result.toOption

                                        let disposable =
                                            staging
                                            || (digest.IsSome
                                                && (scalar
                                                        transaction
                                                        "SELECT COUNT(*) FROM content_objects WHERE digest = @digest AND available = 1;"
                                                        [ "@digest", box name ]
                                                    |> unbox<int64>) = 0L)

                                        if
                                            disposable
                                            && not (File.GetAttributes(path).HasFlag FileAttributes.Directory)
                                        then
                                            deletions.Add path |> ignore

                            { retainedBytes = retained
                              removedRecords = removed
                              removedContent = 0
                              budgetMet = retained <= maximumBytes },
                            List.ofSeq deletions)

                    committed
                    |> Result.map (fun (report, paths) ->
                        let mutable removed = 0

                        for path in paths do
                            try
                                File.Delete path
                                removed <- removed + 1
                            with
                            | :? IOException
                            | :? UnauthorizedAccessException -> ()

                        { report with removedContent = removed })
                with
                | :? StoreFailure -> reraise ()
                | failure -> Error failure.Message)
