namespace Galatea.Runtime

open System
open System.Globalization
open System.IO
open System.Text
open System.Text.Json
open Galatea.Core
open Microsoft.Data.Sqlite

type StateProjectionResult =
    private
        { profilePathValue: string
          goalsPathValue: string
          memoryPathValue: string }

module StateProjectionResult =
    let profilePath result = result.profilePathValue
    let goalsPath result = result.goalsPathValue
    let memoryPath result = result.memoryPathValue

[<RequireQualifiedAccess>]
type StateProjectionFailure =
    | InvalidContentReference of ContentFailure
    | CorruptStore of message: string
    | StorageFailure of message: string

type StateProjectionError = { reason: StateProjectionFailure }

module StateProjection =

    let private rebuildGate = obj ()

    let private header =
        "<!-- Generated from state.sqlite. This file is a rebuildable view, not authoritative state. -->\n"

    let private json (value: string) = JsonSerializer.Serialize value

    let private appendContent (builder: StringBuilder) content =
        content
        |> StateContent.content
        |> List.iteri (fun index part ->
            match part with
            | AgentContent.Text text ->
                builder.Append("- part ").Append(index).Append(" text: ").AppendLine(json (ExactText.value text))
                |> ignore
            | AgentContent.Reference reference
            | AgentContent.Media reference ->
                let kind =
                    match part with
                    | AgentContent.Reference _ -> "reference"
                    | AgentContent.Media _ -> "media"
                    | AgentContent.Text _ -> invalidOp "content part kind changed during projection"

                builder
                    .Append("- part ")
                    .Append(index)
                    .Append(' ')
                    .Append(kind)
                    .Append(": digest=")
                    .Append(reference |> ExactContentRef.digest |> ContentDigest.toText)
                    .Append(" media_type=")
                    .Append(json (ExactContentRef.mediaType reference))
                    .Append(" byte_length=")
                    .Append(ExactContentRef.byteLength reference)
                |> ignore

                reference
                |> ExactContentRef.preview
                |> Option.iter (fun preview ->
                    builder.Append(" preview=").Append(json (ExactText.value preview)) |> ignore)

                builder.AppendLine() |> ignore)

    let private evidenceText =
        function
        | EvidenceRef.Event id -> "event:" + EventId.toText id
        | EvidenceRef.History id -> "history:" + HistoryId.toText id
        | EvidenceRef.Content digest -> "content:" + ContentDigest.toText digest

    let private appendEvidence (builder: StringBuilder) evidence =
        evidence
        |> Evidence.references
        |> List.iter (fun reference -> builder.Append("  - ").AppendLine(evidenceText reference) |> ignore)

    let private profileView profile =
        let builder = StringBuilder(header)
        builder.AppendLine("# Profile").AppendLine() |> ignore

        builder
            .Append("revision: ")
            .AppendLine((Revision.toInt64 (Profile.revision profile)).ToString(CultureInfo.InvariantCulture))
        |> ignore

        builder.AppendLine("content:") |> ignore
        appendContent builder (Profile.content profile)
        builder.ToString()

    let private goalStatus =
        function
        | GoalStatus.Active -> "active"
        | GoalStatus.Deferred _ -> "deferred"
        | GoalStatus.Completed _ -> "completed"
        | GoalStatus.Retired _ -> "retired"

    let private goalsView goals =
        let builder = StringBuilder(header)
        builder.AppendLine("# Goals").AppendLine() |> ignore

        if List.isEmpty goals then
            builder.AppendLine("No current goals.") |> ignore
        else
            goals
            |> List.iter (fun goal ->
                let status = Goal.status goal

                builder.Append("## ").AppendLine(GoalId.toText (Goal.id goal)).AppendLine()
                |> ignore

                builder
                    .Append("revision: ")
                    .AppendLine((Revision.toInt64 (Goal.revision goal)).ToString(CultureInfo.InvariantCulture))
                |> ignore

                builder.Append("status: ").AppendLine(goalStatus status) |> ignore

                status
                |> GoalStatus.reason
                |> Option.iter (fun reason ->
                    builder.Append("reason: ").AppendLine(json (reason |> NonBlankText.text |> ExactText.value))
                    |> ignore)

                status
                |> GoalStatus.evidence
                |> Option.iter (fun evidence ->
                    builder.AppendLine("evidence:") |> ignore
                    appendEvidence builder evidence)

                builder.AppendLine("content:") |> ignore
                appendContent builder (Goal.content goal)
                builder.AppendLine() |> ignore)

        builder.ToString()

    let private appendMemoryKind (builder: StringBuilder) kind =
        match kind with
        | MemoryKind.Note -> builder.AppendLine("kind: note") |> ignore
        | MemoryKind.DirectStatement -> builder.AppendLine("kind: direct_statement") |> ignore
        | MemoryKind.Observation -> builder.AppendLine("kind: observation") |> ignore
        | MemoryKind.Inference metadata ->
            builder.AppendLine("kind: inference") |> ignore

            builder
                .Append("confidence: ")
                .AppendLine((Confidence.value metadata.confidence).ToString(CultureInfo.InvariantCulture))
            |> ignore

            builder
                .Append("uncertainty: ")
                .AppendLine(json (metadata.uncertainty |> NonBlankText.text |> ExactText.value))
            |> ignore
        | MemoryKind.Summary metadata ->
            builder.AppendLine("kind: summary") |> ignore

            builder.Append("scope: ").AppendLine(json (metadata.scope |> NonBlankText.text |> ExactText.value))
            |> ignore

            builder
                .Append("known_omissions: ")
                .AppendLine(json (metadata.knownOmissions |> NonBlankText.text |> ExactText.value))
            |> ignore

    let private memoryView memories =
        let builder = StringBuilder(header)
        builder.AppendLine("# Memory").AppendLine() |> ignore

        if List.isEmpty memories then
            builder.AppendLine("No current memory items.") |> ignore
        else
            memories
            |> List.iter (fun memory ->
                let body = Memory.body memory

                builder.Append("## ").AppendLine(MemoryItemId.toText (Memory.id memory)).AppendLine()
                |> ignore

                builder
                    .Append("revision: ")
                    .AppendLine((Revision.toInt64 (Memory.revision memory)).ToString(CultureInfo.InvariantCulture))
                |> ignore

                builder
                    .Append("pin: ")
                    .AppendLine(
                        if Memory.pin memory = MemoryPin.Pinned then
                            "pinned"
                        else
                            "unpinned"
                    )
                |> ignore

                appendMemoryKind builder (MemoryBody.kind body)
                builder.AppendLine("evidence:") |> ignore
                appendEvidence builder (MemoryBody.evidence body)
                builder.AppendLine("content:") |> ignore
                appendContent builder (MemoryBody.content body)
                builder.AppendLine() |> ignore)

        builder.ToString()

    let private writeAtomic (path: string) (value: string) =
        let directory = Path.GetDirectoryName path
        Directory.CreateDirectory directory |> ignore

        let staging =
            Path.Combine(directory, "." + Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N") + ".tmp")

        try
            let writeStaging () =
                use stream =
                    new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None)

                use writer = new StreamWriter(stream, UTF8Encoding(false, true))
                writer.Write value
                writer.Flush()
                stream.Flush true

            writeStaging ()
            File.Move(staging, path, true)
        finally
            if File.Exists staging then
                File.Delete staging

    let rebuild stateLimits agent =
        lock rebuildGate (fun () ->
            try
                use connection = Store.openConnection SqliteOpenMode.ReadOnly (Agent.store agent)

                use transaction = connection.BeginTransaction(true)

                match State.loadCurrentViewsInTransaction stateLimits agent connection transaction with
                | Error failure -> Error { reason = StateProjectionFailure.InvalidContentReference failure }
                | Ok views ->
                    let profile = profileView (CurrentViews.profile views)
                    let goals = goalsView (CurrentViews.goals views)
                    let memory = memoryView (CurrentViews.memories views)
                    transaction.Commit()

                    let directory = Path.Combine(Store.directoryPath (Agent.store agent), "views")

                    let profilePath = Path.Combine(directory, "profile.md")
                    let goalsPath = Path.Combine(directory, "goals.md")
                    let memoryPath = Path.Combine(directory, "memory.md")
                    writeAtomic profilePath profile
                    writeAtomic goalsPath goals
                    writeAtomic memoryPath memory

                    Ok
                        { profilePathValue = profilePath
                          goalsPathValue = goalsPath
                          memoryPathValue = memoryPath }
            with
            | :? InvalidOperationException as failure ->
                Error { reason = StateProjectionFailure.CorruptStore failure.Message }
            | :? SqliteException as failure -> Error { reason = StateProjectionFailure.StorageFailure failure.Message }
            | :? IOException as failure -> Error { reason = StateProjectionFailure.StorageFailure failure.Message }
            | :? UnauthorizedAccessException as failure ->
                Error { reason = StateProjectionFailure.StorageFailure failure.Message })
