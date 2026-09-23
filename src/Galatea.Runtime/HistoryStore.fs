namespace Galatea.Runtime

open System
open Galatea.Core
open StoreRecords

[<AutoOpen>]
module HistoryStore =
    type Store with
        member this.ToolSelection(session: SessionId) =
            this.Transact(fun transaction ->
                query
                    transaction
                    "SELECT contract_keys FROM tool_selections WHERE session_id = @session ORDER BY position DESC LIMIT 1;"
                    [ "@session", box (SessionId.toText session) ]
                    (fun reader -> Serialization.decode<string list> (reader.GetFieldValue<byte[]> 0))
                |> List.tryHead)

        member this.SelectTools(callId: CallId, contractKeys: string list) =
            this.Transact(fun transaction ->
                let call, _ = callIn transaction callId

                let prior =
                    query
                        transaction
                        "SELECT contract_keys FROM tool_selections WHERE call_id = @call;"
                        [ "@call", box (CallId.toText callId) ]
                        (fun reader -> Serialization.decode<string list> (reader.GetFieldValue<byte[]> 0))
                    |> List.tryHead

                match prior with
                | Some keys when keys <> contractKeys -> invalidOp "This Call already recorded another tool selection."
                | Some _ -> ()
                | None ->
                    execute
                        transaction
                        "INSERT INTO tool_selections(call_id, session_id, position, contract_keys) VALUES (@call, @session, @position, @keys);"
                        [ "@call", box (CallId.toText callId)
                          "@session", box (SessionId.toText call.session)
                          "@position", box (nextPosition transaction)
                          "@keys", box (Serialization.encode contractKeys) ]
                    |> ignore)

        member this.CallCancelled(id) =
            this.Transact(fun transaction -> callIn transaction id |> fst |> callCancelled transaction)

        member this.Call(id) =
            this.Transact(fun transaction -> callIn transaction id |> fst)

        member this.HasReturnedAttempt(call: CallId) =
            this.Transact(fun transaction ->
                scalar
                    transaction
                    "SELECT COUNT(*) FROM attempts WHERE call_id = @call AND completed = 1 AND json_extract(metadata, '$.outcome') = 'returned';"
                    [ "@call", box (CallId.toText call) ]
                |> unbox<int64> > 0L)

        member this.Conversation(session, limits) =
            this.Transact(fun transaction ->
                let latest =
                    query
                        transaction
                        "SELECT a.payload FROM attempts a JOIN calls c ON c.id = a.call_id WHERE c.session_id = @session AND c.kind = 'model' AND a.context_committed = 1 ORDER BY a.position DESC LIMIT 1;"
                        [ "@session", box (SessionId.toText session) ]
                        (fun reader -> Serialization.decode<Attempt> (reader.GetFieldValue<byte[]> 0))
                    |> List.tryFind (fun attempt -> attempt.request.IsSome)

                match latest with
                | Some { request = Some { purpose = ModelPurpose.Compact cut }
                         call = call } ->
                    let summary =
                        query
                            transaction
                            "SELECT payload FROM inputs WHERE consumed_by = @call ORDER BY position DESC LIMIT 1;"
                            [ "@call", box (CallId.toText call) ]
                            (fun reader -> Serialization.decode<Input> (reader.GetFieldValue<byte[]> 0))
                        |> List.tryHead
                        |> Option.defaultWith (fun () -> invalidOp "Compaction summary is missing.")

                    Transcript.input summary :: cut.retained, []
                | Some({ request = Some request
                         outcome = Some(CallOutcome.Returned(AttemptOutput.Model response)) } as attempt) ->
                    let controls = dispatchControlsIn transaction session
                    let call, _ = callIn transaction attempt.call

                    let response =
                        if
                            call.position < controls.cancelPosition
                            && attempt.position > controls.cancelPosition
                        then
                            { response with
                                items = []
                                envelope = None }
                        else
                            response

                    let history =
                        request.conversation
                        @ (Admission.items limits request.tools response |> Transcript.response)

                    let envelopes = request.envelopes @ (response.envelope |> Option.toList)
                    history, envelopes
                | Some { request = Some request } -> request.conversation, request.envelopes
                | _ -> [], [])

        member this.BudgetUsage(session) =
            this.Transact(fun transaction ->
                scalar
                    transaction
                    "SELECT COALESCE(SUM(a.charge), 0) FROM attempts a JOIN calls c ON c.id = a.call_id JOIN sessions s ON s.id = c.session_id WHERE s.root_id = @session;"
                    [ "@session", box (SessionId.toText (rootSessionIn transaction session)) ]
                |> unbox<int64>)

        member this.Resources(session) =
            this.Transact(fun transaction ->
                let charged =
                    scalar
                        transaction
                        "SELECT COALESCE(SUM(a.charge), 0) FROM attempts a JOIN calls c ON c.id = a.call_id JOIN sessions s ON s.id = c.session_id WHERE s.root_id = @root;"
                        [ "@root", box (SessionId.toText (rootSessionIn transaction session)) ]
                    |> unbox<int64>

                let capacity sql limit =
                    let used = scalar transaction sql [] |> unbox<int64>

                    {| used = used
                       limit = limit
                       available = max 0L (int64 limit - used) |}

                {| tokens_charged = charged
                   balance =
                    (dispatchControlsIn transaction session).budget
                    |> Option.map (fun budget -> max 0L (budget - charged))
                   capacity =
                    {| calls =
                        capacity
                            "SELECT COUNT(*) FROM calls WHERE state = 'running';"
                            transaction.limits.maxRunningCalls
                       provider_turns =
                        capacity
                            "SELECT COUNT(*) FROM calls WHERE kind = 'model' AND state = 'running';"
                            transaction.limits.maxProviderTurns
                       subagents =
                        capacity
                            "SELECT COUNT(*) FROM sessions WHERE root_id <> id AND ended = 0;"
                            transaction.limits.maxSubagents |} |})

        member this.Attempts() =
            this.Transact(fun transaction ->
                query
                    transaction
                    "SELECT payload FROM attempts WHERE payload IS NOT NULL ORDER BY position;"
                    []
                    (fun reader -> Serialization.decode<Attempt> (reader.GetFieldValue<byte[]> 0)))

        member this.Calls() =
            this.Transact(fun transaction ->
                query
                    transaction
                    "SELECT payload, state FROM calls WHERE payload IS NOT NULL ORDER BY position;"
                    []
                    (fun reader -> Serialization.decode<Call> (reader.GetFieldValue<byte[]> 0), reader.GetString 1))

        member this.OriginAttempt(parent) =
            this.Transact(fun transaction ->
                match parent with
                | None -> None
                | Some id ->
                    query
                        transaction
                        "SELECT id FROM attempts WHERE call_id = @id AND completed = 1 ORDER BY position DESC LIMIT 1;"
                        [ "@id", box (CallId.toText id) ]
                        (fun reader -> AttemptId.tryParse (reader.GetString 0) |> Database.require)
                    |> List.tryHead)

        member this.ActiveCalls() =
            this.Transact(fun transaction ->
                query
                    transaction
                    "SELECT payload, state FROM calls WHERE state <> 'settled' ORDER BY position;"
                    []
                    (fun reader -> Serialization.decode<Call> (reader.GetFieldValue<byte[]> 0), reader.GetString 1))

        member this.CallState(id) =
            this.Transact(fun transaction -> callIn transaction id |> snd)
