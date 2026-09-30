namespace Galatea.Runtime

open Galatea.Core
open StoreRecords

module internal CheckWork =
    let admit transaction session (parent: Call) identity (requiredChecks: Set<string>) allowNew bind =
        let binding = effectiveSessionIn transaction session |> Option.get |> _.binding

        requiredChecks
        |> Set.toList
        |> List.choose (fun name ->
            let id = CallId.derive (identity @ [ name ]) |> Database.require

            match
                query
                    transaction
                    "SELECT payload, state FROM calls WHERE id = @id;"
                    [ "@id", box (CallId.toText id) ]
                    (fun reader -> Serialization.decode<Call> (reader.GetFieldValue<byte[]> 0), reader.GetString 1)
                |> List.tryHead
            with
            | Some existing -> Some existing
            | None when not allowNew -> None
            | None ->
                if not (Set.contains "check" binding.tools) then
                    invalidOp "This Session does not grant the check tool."

                let request =
                    { name = "check"
                      arguments =
                        ExactText.tryCreate 4096L (System.Text.Json.JsonSerializer.Serialize {| name = name |})
                        |> Database.require }

                let fingerprint, policy, key = bind id request |> Database.require

                let call =
                    { id = id
                      session = session
                      position = nextPosition transaction
                      parent = Some parent.id
                      target = CallTarget.Tool(request, None)
                      binding = binding
                      adapterFingerprint = fingerprint
                      replayPolicy = policy
                      exclusionKey = key }

                appendCall transaction call
                Some(call, "admitted"))

    let pending transaction (call: Call, state) =
        state = "admitted"
        || state = "running"
        || (scalar
                transaction
                "SELECT COUNT(*) FROM deferred_results WHERE call_id = @call AND state = 'pending';"
                [ "@call", box (CallId.toText call.id) ]
            |> unbox<int64> > 0L)
