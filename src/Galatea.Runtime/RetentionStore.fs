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
            "SELECT COALESCE(SUM(size), 0) FROM (SELECT length(payload) AS size FROM inputs UNION ALL SELECT length(payload) FROM calls UNION ALL SELECT length(payload) FROM attempts UNION ALL SELECT length(payload) FROM request_context);"
            []
        |> unbox<int64>

    // Return the bytes actually freed; shared entries remain until their last owner is removed.
    let private pruneContext transaction =
        query transaction """
            WITH RECURSIVE retained(id) AS (
                SELECT json_extract(payload, '$.request.prefix') FROM attempts WHERE payload IS NOT NULL
                UNION SELECT json_extract(payload, '$.request.tools') FROM attempts WHERE payload IS NOT NULL
                UNION SELECT json_extract(payload, '$.request.conversation') FROM attempts WHERE payload IS NOT NULL
                UNION SELECT json_extract(payload, '$.request.envelopes') FROM attempts WHERE payload IS NOT NULL
                UNION SELECT n.parent FROM request_context n JOIN retained r ON n.id = r.id WHERE n.parent IS NOT NULL
            )
            DELETE FROM request_context WHERE id NOT IN (SELECT id FROM retained WHERE id IS NOT NULL)
            RETURNING length(payload);
            """ [] (fun reader -> reader.GetInt64 0)
        |> List.sum

    type Store with
        member this.CleanHistory(maximumBytes: int64, maximumRecords: int, ?cleanContent: bool) =
            this.WithContentLock(fun () ->
                try
                    let committed =
                        this.Transact(fun transaction ->
                            if maximumBytes < 0L || maximumRecords < 1 || maximumRecords > 1024 then
                                Dispatch.reject "Retention bounds are invalid."

                            let mutable retained = retainedBytes transaction - pruneContext transaction

                            let candidates =
                                if retained <= maximumBytes then
                                    []
                                else
                                    query transaction """
                                        WITH RECURSIVE
                                        boundaries AS (
                                            SELECT s.id AS session_id, s.ended,
                                                CASE WHEN s.ended = 1 THEN 9223372036854775807 ELSE json_extract(i.metadata, '$.coveredThrough') END AS cut,
                                                CASE WHEN s.ended = 0 THEN i.id END AS summary
                                            FROM sessions s LEFT JOIN inputs i ON i.session_id = s.id AND i.kind = 'summary'
                                            AND i.position = (SELECT MAX(latest.position) FROM inputs latest WHERE latest.session_id = s.id AND latest.kind = 'summary')
                                            WHERE s.ended = 1 OR i.id IS NOT NULL
                                        ), protected(id) AS (
                                            SELECT id FROM calls WHERE state <> 'settled'
                                            UNION
                                            SELECT call_id FROM deferred_results WHERE state = 'pending'
                                            UNION
                                            SELECT a.call_id FROM goals g JOIN attempts a ON a.id = g.decision_id WHERE g.state IN ('active', 'waiting')
                                            UNION
                                            SELECT a.call_id FROM goals g JOIN calls c ON c.session_id = g.session_id AND c.goal_revision = g.revision
                                            JOIN attempts a ON a.call_id = c.id WHERE g.state IN ('active', 'waiting') AND a.purpose = 'respond'
                                            AND a.position = (SELECT MAX(x.position) FROM attempts x JOIN calls y ON y.id = x.call_id WHERE y.session_id = g.session_id AND y.goal_revision = g.revision AND x.purpose = 'respond' AND x.context_committed = 1)
                                            UNION
                                            SELECT r.call_id FROM goals g JOIN calls c ON c.session_id = g.session_id
                                            JOIN check_observations r ON r.call_id = c.id WHERE g.state IN ('active', 'waiting')
                                            AND NOT EXISTS (SELECT 1 FROM check_observations newer JOIN calls nc ON nc.id = newer.call_id WHERE nc.session_id = g.session_id AND newer.requirement = r.requirement AND newer.version IS r.version AND newer.adapter = r.adapter AND newer.position > r.position)
                                            UNION
                                            SELECT assignment_call FROM sessions WHERE ended = 0 AND assignment_call IS NOT NULL
                                            UNION
                                            SELECT a.call_id FROM sessions s JOIN calls c ON c.session_id = s.id JOIN attempts a ON a.call_id = c.id
                                            WHERE s.assignment_call IS NOT NULL AND s.ended = 0 AND a.purpose = 'respond' AND a.context_committed = 1
                                            AND a.position = (SELECT MAX(x.position) FROM attempts x JOIN calls y ON y.id = x.call_id WHERE y.session_id = s.id AND x.purpose = 'respond' AND x.context_committed = 1)
                                            UNION
                                            SELECT r.call_id FROM sessions s JOIN calls c ON c.session_id = s.id
                                            JOIN check_observations r ON r.call_id = c.id WHERE s.assignment_call IS NOT NULL AND s.ended = 0
                                            AND NOT EXISTS (SELECT 1 FROM check_observations newer JOIN calls nc ON nc.id = newer.call_id WHERE nc.session_id = s.id AND newer.requirement = r.requirement AND newer.version IS r.version AND newer.adapter = r.adapter AND newer.position > r.position)
                                            UNION
                                            SELECT json_extract(metadata, '$.parent') FROM inputs WHERE consumed_by IS NULL AND retired = 0
                                            UNION
                                            SELECT c.parent_id FROM calls c JOIN protected p ON c.id = p.id WHERE c.parent_id IS NOT NULL
                                        ), candidates AS (
                                            SELECT 'input' AS kind, i.id, i.position, length(i.payload) AS size FROM inputs i JOIN boundaries b ON b.session_id = i.session_id
                                            WHERE i.payload IS NOT NULL AND i.position <= b.cut AND (b.summary IS NULL OR i.id <> b.summary)
                                            AND (b.ended = 1 OR i.consumed_by IS NOT NULL OR i.retired = 1)
                                            AND NOT EXISTS (SELECT 1 FROM goals g WHERE g.source_input = i.id AND g.state IN ('active', 'waiting'))
                                            AND NOT EXISTS (SELECT 1 FROM protected p WHERE p.id = i.consumed_by OR p.id = json_extract(i.metadata, '$.parent'))
                                            AND NOT EXISTS (SELECT 1 FROM check_observations r JOIN protected p ON p.id = r.call_id WHERE r.input_id = i.id)
                                            UNION ALL
                                            SELECT 'call', c.id, c.position, length(c.payload) FROM calls c JOIN boundaries b ON b.session_id = c.session_id
                                            WHERE c.payload IS NOT NULL AND c.position <= b.cut AND c.state = 'settled'
                                            AND NOT EXISTS (SELECT 1 FROM protected p WHERE p.id = c.id)
                                            UNION ALL
                                            SELECT 'attempt', a.id, a.position, length(a.payload) FROM attempts a JOIN calls c ON c.id = a.call_id JOIN boundaries b ON b.session_id = c.session_id
                                            WHERE a.payload IS NOT NULL AND a.position <= b.cut AND a.completed = 1
                                            AND NOT EXISTS (SELECT 1 FROM protected p WHERE p.id = c.id)
                                        ) SELECT kind, id, size FROM candidates ORDER BY position LIMIT @limit;
                                        """ [ "@limit", box maximumRecords ] (fun reader ->
                                        reader.GetString 0, reader.GetString 1, reader.GetInt64 2)

                            let mutable removed = 0

                            for kind, id, size in candidates do
                                if retained > maximumBytes then
                                    let sql =
                                        match kind with
                                        | "input" -> "UPDATE inputs SET payload = NULL WHERE id = @id;"
                                        | "call" -> "UPDATE calls SET payload = NULL WHERE id = @id;"
                                        | "attempt" ->
                                            "UPDATE attempts SET payload = NULL, purpose = NULL, context_committed = 0 WHERE id = @id;"
                                        | _ -> invalidOp "Unknown retained record kind."

                                    execute transaction sql [ "@id", box id ] |> ignore

                                    execute
                                        transaction
                                        "DELETE FROM record_content WHERE record_kind = @kind AND record_id = @id;"
                                        [ "@kind", box kind; "@id", box id ]
                                    |> ignore

                                    let sharedBytes = if kind = "attempt" then pruneContext transaction else 0L
                                    retained <- retained - size - sharedBytes
                                    removed <- removed + 1

                            // Content can be retained before the result Input commits. At a
                            // quiescent checkpoint there is no producer between those steps.
                            let active =
                                scalar
                                    transaction
                                    "SELECT (SELECT COUNT(*) FROM calls WHERE state <> 'settled') + (SELECT COUNT(*) FROM inputs i JOIN sessions s ON s.id = i.session_id WHERE i.consumed_by IS NULL AND i.retired = 0 AND i.useful = 1 AND s.ended = 0) + (SELECT COUNT(*) FROM sessions WHERE json_extract(controls, '$.compactRequested') = 1);"
                                    []
                                |> unbox<int64>

                            let deletions = ResizeArray<string>()

                            if defaultArg cleanContent true && active = 0L then
                                let directory = Path.Combine(this.Directory, "content")

                                if
                                    Directory.Exists directory
                                    && File.GetAttributes(directory).HasFlag FileAttributes.ReparsePoint
                                then
                                    invalidOp "Content directory cannot be a link."

                                let unreferenced =
                                    query
                                        transaction
                                        "SELECT digest FROM content_objects o WHERE available = 1 AND NOT EXISTS (SELECT 1 FROM record_content r WHERE r.digest = o.digest) ORDER BY position LIMIT @limit;"
                                        [ "@limit", box maximumRecords ]
                                        (fun reader -> reader.GetString 0)

                                for digest in unreferenced do
                                    // The identity remains; unavailable bytes are never reconstructed.
                                    execute
                                        transaction
                                        "UPDATE content_objects SET available = 0 WHERE digest = @digest;"
                                        [ "@digest", box digest ]
                                    |> ignore

                                    let digest =
                                        ContentDigest.tryParse digest |> Database.require |> ContentDigest.toText

                                    deletions.Add(Path.Combine(this.Directory, "content", digest))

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
                                            deletions.Add path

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
