namespace Galatea.Runtime

open Galatea.Core
open StoreRecords

[<AutoOpen>]
module CheckStore =
    type Store with
        member this.CheckEvidence(session, fingerprint, version) =
            this.Transact(fun transaction ->
                query
                    transaction
                    """
                    WITH latest AS (
                        SELECT a.call_id, a.position, r.requirement, r.version, r.verdict,
                            row_number() OVER (PARTITION BY r.requirement ORDER BY a.position DESC) AS recent
                        FROM check_results r JOIN attempts a ON a.id = r.attempt_id JOIN calls c ON c.id = a.call_id
                        WHERE c.session_id = @session AND r.adapter = @adapter AND (r.version = @version OR r.version IS NULL)
                    ) SELECT call_id, position, requirement, version, verdict FROM latest WHERE recent = 1 ORDER BY requirement;
                    """
                    [ "@session", box (SessionId.toText session)
                      "@adapter", box fingerprint
                      "@version", box (ContentDigest.toText version) ]
                    (fun reader ->
                        { call = CallId.tryParse (reader.GetString 0) |> Database.require
                          position = reader.GetInt64 1
                          requirement = reader.GetString 2
                          version =
                            if reader.IsDBNull 3 then
                                None
                            else
                                Some(ContentDigest.tryParse (reader.GetString 3) |> Database.require)
                          verdict = CheckResults.parseVerdict (reader.GetString 4) }))
