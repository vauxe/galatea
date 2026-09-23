namespace Galatea.Runtime

open Galatea.Core
open StoreRecords

[<AutoOpen>]
module DeferredStore =
    type Store with
        member this.ScheduleTimer(limits, callId, Instant due, body: AgentContent) =
            this.Transact(fun transaction ->
                let label =
                    ContentPart.Text(
                        ExactText.tryCreate limits.maxInlineUtf8Bytes ("Timer " + CallId.toText callId + " is due.")
                        |> Database.require
                    )

                let body =
                    AgentContent.tryCreate limits (label :: AgentContent.content body)
                    |> Database.require

                let call, state = callIn transaction callId

                let meaning =
                    Serialization.encode body
                    |> ContentDigest.compute System.Int64.MaxValue
                    |> Database.require
                    |> ContentDigest.toText

                let existing =
                    query
                        transaction
                        "SELECT kind, due_at, meaning_digest FROM deferred_results WHERE call_id = @call;"
                        [ "@call", box (CallId.toText callId) ]
                        (fun reader -> reader.GetString 0, reader.GetInt64 1, reader.GetString 2)
                    |> List.tryHead

                match existing with
                | Some(kind, savedDue, saved) ->
                    if kind <> "timer" || savedDue <> due || saved <> meaning then
                        invalidOp "This Call already scheduled different work."
                | None ->
                    let controls = dispatchControlsIn transaction call.session

                    if state <> "running" || controls.ended || call.position < controls.cancelPosition then
                        invalidOp "This Call can no longer schedule work."

                    match call.target with
                    | CallTarget.Tool(tool, _) when tool.name = "timer" -> ()
                    | _ -> invalidOp "A timer must originate from its admitted tool Call."

                    if due < 0L then
                        invalidOp "Timer due time must be a UTC instant."

                    execute
                        transaction
                        "INSERT INTO deferred_results(call_id, session_id, kind, meaning_digest, due_at, state, payload) VALUES (@call, @session, 'timer', @meaning, @due, 'pending', @payload);"
                        [ "@call", box (CallId.toText callId)
                          "@session", box (SessionId.toText call.session)
                          "@due", box due
                          "@meaning", box meaning
                          "@payload", Database.blob body ]
                    |> ignore

                    rememberContent transaction "deferred" (CallId.toText callId) [ body ])

        member this.CancelTimer(sourceCall, timerCall) =
            this.Transact(fun transaction ->
                let source, state = callIn transaction sourceCall
                let controls = dispatchControlsIn transaction source.session

                match source.target with
                | CallTarget.Tool(tool, _) when tool.name = "timer" -> ()
                | _ -> invalidOp "Timer cancellation requires its admitted tool Call."

                if
                    state <> "running"
                    || controls.ended
                    || source.position < controls.cancelPosition
                then
                    invalidOp "This Call can no longer cancel a timer."

                let target =
                    query
                        transaction
                        "SELECT session_id, state FROM deferred_results WHERE call_id = @call AND kind = 'timer';"
                        [ "@call", box (CallId.toText timerCall) ]
                        (fun reader -> reader.GetString 0, reader.GetString 1)
                    |> List.tryHead

                match target with
                | Some(owner, _) when owner <> SessionId.toText source.session ->
                    invalidOp "Timer belongs to another Session."
                | None -> invalidOp "Timer is unavailable."
                | Some(_, "delivered") -> "delivered"
                | Some _ ->
                    execute
                        transaction
                        "UPDATE deferred_results SET state = 'cancelled', payload = NULL WHERE call_id = @call;"
                        [ "@call", box (CallId.toText timerCall) ]
                    |> ignore

                    execute
                        transaction
                        "DELETE FROM record_content WHERE record_kind = 'deferred' AND record_id = @call;"
                        [ "@call", box (CallId.toText timerCall) ]
                    |> ignore

                    "cancelled")

        member this.DeliverDueTimers(sessionId, Instant now) =
            this.Transact(fun transaction ->
                let due =
                    query
                        transaction
                        "SELECT d.call_id, d.payload FROM deferred_results d JOIN calls c ON c.id = d.call_id WHERE d.session_id = @session AND d.kind = 'timer' AND d.state = 'pending' AND d.due_at <= @now AND c.state = 'settled' AND c.initial_result = 1 ORDER BY d.due_at, c.position LIMIT 128;"
                        [ "@session", box (SessionId.toText sessionId); "@now", box now ]
                        (fun reader ->
                            CallId.tryParse (reader.GetString 0) |> Database.require,
                            Serialization.decode<AgentContent> (reader.GetFieldValue<byte[]> 1))

                for call, body in due do
                    let input =
                        derivedInput transaction sessionId call "deferred" InputKind.Completion body

                    execute
                        transaction
                        "UPDATE deferred_results SET state = 'delivered', completion_id = @input, payload = NULL WHERE call_id = @call;"
                        [ "@input", box (InputId.toText input.id); "@call", box (CallId.toText call) ]
                    |> ignore

                    execute
                        transaction
                        "DELETE FROM record_content WHERE record_kind = 'deferred' AND record_id = @call;"
                        [ "@call", box (CallId.toText call) ]
                    |> ignore

                due.Length)

        member this.DeferredResults(session) =
            this.Transact(fun transaction ->
                query
                    transaction
                    "SELECT call_id, kind, due_at, state FROM deferred_results WHERE session_id = @session AND state = 'pending' ORDER BY due_at LIMIT 128;"
                    [ "@session", box (SessionId.toText session) ]
                    (fun reader ->
                        {| call = reader.GetString 0
                           kind = reader.GetString 1
                           due = if reader.IsDBNull 2 then None else Some(reader.GetInt64 2)
                           state = reader.GetString 3 |}))

        member this.HasPendingTimer() =
            this.Transact(fun transaction ->
                scalar
                    transaction
                    "SELECT EXISTS(SELECT 1 FROM deferred_results d JOIN calls c ON c.id = d.call_id WHERE d.kind = 'timer' AND d.state = 'pending' AND c.state = 'settled' AND c.initial_result = 1);"
                    []
                |> unbox<int64>
                <> 0L)
