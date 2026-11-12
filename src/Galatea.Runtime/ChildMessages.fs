namespace Galatea.Runtime

open Galatea.Core
open StoreRecords

/// Local delivery uses one transaction. It never invokes an adapter or occupies tool capacity.
module internal ChildMessages =
    let requireExecutionCapacity transaction =
        let count =
            scalar transaction "SELECT COUNT(*) FROM sessions WHERE root_id <> id AND report_input IS NULL;" []
            |> unbox<int64>

        if count >= int64 transaction.limits.maxSubagents then
            Dispatch.reject "Child execution capacity is full."

    let capacity transaction parent =
        let used =
            scalar
                transaction
                """
                SELECT (SELECT COUNT(*) FROM entries WHERE session_id = @parent
                         AND kind IN ('message', 'observation', 'context_only') AND consumed_by IS NULL AND retired = 0)
                     + (SELECT COUNT(*) FROM sessions s JOIN calls c ON c.id = s.execution_call
                         WHERE c.session_id = @parent AND s.report_input IS NULL);
                """
                [ "@parent", box (SessionId.toText parent) ]
            |> unbox<int64>

        used < int64 transaction.limits.maxPendingInputs

    /// User input and follow-up tools share the same final-notification reservation.
    let activate transaction session position =
        match sessionIn transaction session |> Option.bind _.assignment with
        | None -> ()
        | Some assignment ->
            let complete =
                scalar
                    transaction
                    "SELECT report_input IS NOT NULL FROM sessions WHERE id = @session;"
                    [ "@session", box (SessionId.toText session) ]
                |> unbox<int64>
                <> 0L

            if complete then
                requireExecutionCapacity transaction

                if not (capacity transaction assignment.parent) then
                    Dispatch.reject "Parent inbox cannot reserve a final notification."

                execute
                    transaction
                    "UPDATE sessions SET report_input = NULL, execution_position = @position WHERE id = @session;"
                    [ "@session", box (SessionId.toText session); "@position", box position ]
                |> ignore

    /// A notification continues authorized work, but cannot start an otherwise idle recipient.
    let applyWake transaction (input: Input) =
        let active =
            scalar
                transaction
                """
                SELECT EXISTS(SELECT 1 FROM calls WHERE session_id = @session AND cancelled = @active AND state IN ('admitted', 'running'))
                    OR EXISTS(SELECT 1 FROM goals WHERE session_id = @session AND state IN ('active', 'waiting'))
                    OR EXISTS(SELECT 1 FROM entries WHERE session_id = @session AND id <> @input
                              AND consumed_by IS NULL AND retired = 0 AND useful = 1)
                    OR EXISTS(SELECT 1 FROM sessions WHERE id = @session AND execution_call IS NOT NULL AND report_input IS NULL);
                """
                [ "@session", box (SessionId.toText input.session)
                  "@active", box (CallCancellation.code CallCancellation.Active)
                  "@input", box (EntryId.toText input.id) ]
            |> unbox<int64>
            <> 0L

        if not active then
            execute
                transaction
                "UPDATE entries SET useful = 0 WHERE id = @input;"
                [ "@input", box (EntryId.toText input.id) ]
            |> ignore

    let insert transaction origin kind (input: Input) =
        appendInput transaction input kind

        let metadata =
            recordMetadata
                transaction
                input.session
                input
                kind
                (Some input.source)
                (Some origin)
                None
                None
                None
                None
                None

        execute
            transaction
            "UPDATE entries SET metadata = @metadata WHERE id = @id;"
            [ "@metadata", metadata; "@id", box (EntryId.toText input.id) ]
        |> ignore

    let sendNotice transaction session source identity body =
        let assignment =
            sessionIn transaction session
            |> Option.bind _.assignment
            |> Option.defaultWith (fun () -> Dispatch.reject "A child notice requires a parent Session.")

        let id =
            EntryId.derive [ "child-message"; CallId.toText source; identity ]
            |> Result.mapError _.Message
            |> Stored.corruptOnError

        if not (capacity transaction assignment.parent) then
            Dispatch.reject "Recipient inbox capacity is full."

        let input =
            { id = id
              session = assignment.parent
              position = nextPosition transaction
              source = InputSource.Session session
              kind = InputKind.Message
              content = body }

        insert transaction source "child-message" input
        applyWake transaction input
