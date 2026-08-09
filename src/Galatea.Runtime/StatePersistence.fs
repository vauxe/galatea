namespace Galatea.Runtime

open System
open System.Globalization
open System.IO
open Galatea.Core
open Microsoft.Data.Sqlite

module internal StatePersistence =

    let private evidenceText =
        function
        | EvidenceRef.Event id -> "event", EventId.toText id
        | EvidenceRef.History id -> "history", HistoryId.toText id
        | EvidenceRef.Content digest -> "content", ContentDigest.toText digest

    let private insertEvidence
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        table
        ownerColumn
        ownerId
        evidence
        =
        evidence
        |> Evidence.references
        |> List.iteri (fun index reference ->
            let kind, value = evidenceText reference

            Rows.execute
                connection
                transaction
                (sprintf
                    "INSERT INTO %s(%s, evidence_index, kind, reference) VALUES (@owner_id, @evidence_index, @kind, @reference);"
                    table
                    ownerColumn)
                [ "@owner_id", box ownerId
                  "@evidence_index", box index
                  "@kind", box kind
                  "@reference", box value ]
            |> ignore)

    let private insertGoal (connection: SqliteConnection) (transaction: SqliteTransaction) limits goal =
        let content = Goal.content goal
        let contentId = Canonical.contentId (StateContent.content content)

        Rows.insertContent connection transaction (StateLimits.content limits) contentId (StateContent.content content)

        let status, reason, reasonBytes, evidence =
            match Goal.status goal with
            | GoalStatus.Active -> "active", box DBNull.Value, box DBNull.Value, None
            | GoalStatus.Deferred value ->
                let text = NonBlankText.text value
                "deferred", box (ExactText.value text), box (ExactText.utf8ByteLength text), None
            | GoalStatus.Retired value ->
                let text = NonBlankText.text value
                "retired", box (ExactText.value text), box (ExactText.utf8ByteLength text), None
            | GoalStatus.Completed(value, proof) ->
                let text = NonBlankText.text value
                "completed", box (ExactText.value text), box (ExactText.utf8ByteLength text), Some proof

        Rows.execute
            connection
            transaction
            "INSERT INTO goals(goal_id, revision, content_id, status, reason, reason_utf8_bytes) VALUES (@goal_id, @revision, @content_id, @status, @reason, @reason_utf8_bytes);"
            [ "@goal_id", box (GoalId.toText (Goal.id goal))
              "@revision", box (Revision.toInt64 (Goal.revision goal))
              "@content_id", box contentId
              "@status", box status
              "@reason", reason
              "@reason_utf8_bytes", reasonBytes ]
        |> ignore

        evidence
        |> Option.iter (insertEvidence connection transaction "goal_evidence" "goal_id" (GoalId.toText (Goal.id goal)))

    let private nullableNonBlank =
        function
        | None -> box DBNull.Value, box DBNull.Value
        | Some value ->
            let text = NonBlankText.text value
            box (ExactText.value text), box (ExactText.utf8ByteLength text)

    let private insertMemory (connection: SqliteConnection) (transaction: SqliteTransaction) limits position memory =
        let body = Memory.body memory
        let content = MemoryBody.content body
        let contentId = Canonical.contentId (StateContent.content content)

        Rows.insertContent connection transaction (StateLimits.content limits) contentId (StateContent.content content)

        let kind, confidence, uncertainty, scope, omissions =
            match MemoryBody.kind body with
            | MemoryKind.Note -> "note", None, None, None, None
            | MemoryKind.DirectStatement -> "direct_statement", None, None, None, None
            | MemoryKind.Observation -> "observation", None, None, None, None
            | MemoryKind.Inference metadata ->
                "inference",
                Some(Confidence.value metadata.confidence |> _.ToString(CultureInfo.InvariantCulture)),
                Some metadata.uncertainty,
                None,
                None
            | MemoryKind.Summary metadata -> "summary", None, None, Some metadata.scope, Some metadata.knownOmissions

        let uncertainty, uncertaintyBytes = nullableNonBlank uncertainty
        let scope, scopeBytes = nullableNonBlank scope
        let omissions, omissionsBytes = nullableNonBlank omissions

        Rows.execute
            connection
            transaction
            "INSERT INTO memories(memory_position, memory_id, revision, content_id, pin, kind, confidence, uncertainty, uncertainty_utf8_bytes, scope, scope_utf8_bytes, known_omissions, known_omissions_utf8_bytes) VALUES (@memory_position, @memory_id, @revision, @content_id, @pin, @kind, @confidence, @uncertainty, @uncertainty_utf8_bytes, @scope, @scope_utf8_bytes, @known_omissions, @known_omissions_utf8_bytes);"
            [ "@memory_position", (position |> Option.map box |> Option.defaultValue (box DBNull.Value))
              "@memory_id", box (MemoryItemId.toText (Memory.id memory))
              "@revision", box (Revision.toInt64 (Memory.revision memory))
              "@content_id", box contentId
              "@pin",
              box (
                  if Memory.pin memory = MemoryPin.Pinned then
                      "pinned"
                  else
                      "unpinned"
              )
              "@kind", box kind
              "@confidence", (confidence |> Option.map box |> Option.defaultValue (box DBNull.Value))
              "@uncertainty", uncertainty
              "@uncertainty_utf8_bytes", uncertaintyBytes
              "@scope", scope
              "@scope_utf8_bytes", scopeBytes
              "@known_omissions", omissions
              "@known_omissions_utf8_bytes", omissionsBytes ]
        |> ignore

        insertEvidence
            connection
            transaction
            "memory_evidence"
            "memory_id"
            (MemoryItemId.toText (Memory.id memory))
            (MemoryBody.evidence body)

    let internal replaceViews limits (connection: SqliteConnection) (transaction: SqliteTransaction) views =
        let profile = CurrentViews.profile views
        let profileContent = Profile.content profile

        let profileContentId = Canonical.contentId (StateContent.content profileContent)

        Rows.insertContent
            connection
            transaction
            (StateLimits.content limits)
            profileContentId
            (StateContent.content profileContent)

        use positionsCommand = connection.CreateCommand()
        positionsCommand.Transaction <- transaction
        positionsCommand.CommandText <- "SELECT memory_id, memory_position FROM memories;"
        use positionsReader = positionsCommand.ExecuteReader()
        let positions = ResizeArray<string * int64>()

        while positionsReader.Read() do
            positions.Add(positionsReader.GetString(0), positionsReader.GetInt64(1))

        positionsReader.Close()
        let memoryPositions = positions |> Map.ofSeq

        Rows.execute connection transaction "DELETE FROM goal_evidence;" [] |> ignore

        Rows.execute connection transaction "DELETE FROM memory_evidence;" [] |> ignore

        Rows.execute connection transaction "DELETE FROM goals;" [] |> ignore
        Rows.execute connection transaction "DELETE FROM memories;" [] |> ignore

        let updated =
            Rows.execute
                connection
                transaction
                "UPDATE profile SET revision = @revision, content_id = @content_id WHERE singleton = 1;"
                [ "@revision", box (Revision.toInt64 (Profile.revision profile))
                  "@content_id", box profileContentId ]

        if updated <> 1 then
            invalidOp "agent store is missing its profile"

        CurrentViews.goals views |> List.iter (insertGoal connection transaction limits)

        CurrentViews.memories views
        |> List.iter (fun memory ->
            insertMemory
                connection
                transaction
                limits
                (memoryPositions |> Map.tryFind (MemoryItemId.toText (Memory.id memory)))
                memory)
