namespace Galatea.Runtime

open System
open System.Globalization
open System.IO
open System.Text
open System.Text.Json
open Galatea.Core

type AgentViewsResult =
    { profilePath: string
      goalsPath: string
      memoryPath: string }

[<RequireQualifiedAccess>]
type AgentViewsFailure =
    | Store of AgentStoreError
    | StatePayload of string
    | Storage of string

module AgentViews =

    let private gate = obj ()

    let private header =
        "<!-- Generated from agent.sqlite. The agent store is authoritative. -->\n"

    let private pathPart label getter path =
        getter path
        |> Option.ofObj
        |> Option.defaultWith (fun () -> invalidOp (sprintf "path has no %s: %s" label path))

    let private parentDirectory path =
        pathPart "parent directory" Path.GetDirectoryName path

    let private fileName path =
        pathPart "file name" Path.GetFileName path

    let private json (value: string) = JsonSerializer.Serialize value

    let private appendContent (builder: StringBuilder) content =
        content
        |> AgentContent.content
        |> List.iteri (fun index part ->
            match part with
            | ContentPart.Text text ->
                builder
                    .Append("- part ")
                    .Append(index.ToString(CultureInfo.InvariantCulture))
                    .Append(" text: ")
                    .AppendLine(json (ExactText.value text))
                |> ignore
            | ContentPart.Reference reference
            | ContentPart.Media reference ->
                let kind =
                    match part with
                    | ContentPart.Reference _ -> "reference"
                    | ContentPart.Media _ -> "media"
                    | ContentPart.Text _ -> invalidOp "content kind changed"

                builder
                    .Append("- part ")
                    .Append(index.ToString(CultureInfo.InvariantCulture))
                    .Append(' ')
                    .Append(kind)
                    .Append(": digest=")
                    .Append(reference |> ExactContentRef.digest |> ContentDigest.toText)
                    .Append(" media_type=")
                    .Append(json (ExactContentRef.mediaType reference))
                    .Append(" byte_length=")
                    .Append((ExactContentRef.byteLength reference).ToString(CultureInfo.InvariantCulture))
                |> ignore

                reference
                |> ExactContentRef.preview
                |> Option.iter (fun preview ->
                    builder.Append(" preview=").Append(json (ExactText.value preview)) |> ignore)

                builder.AppendLine() |> ignore)

    let private appendEvidence (builder: StringBuilder) evidence =
        evidence
        |> Evidence.references
        |> List.iter (fun reference ->
            let value =
                match reference with
                | EvidenceRef.Event id -> "event:" + EventId.toText id
                | EvidenceRef.History id -> "history:" + HistoryId.toText id
                | EvidenceRef.Content digest -> "content:" + ContentDigest.toText digest

            builder.Append("  - ").AppendLine(value) |> ignore)

    let private profileView state =
        let builder = StringBuilder(header)
        builder.AppendLine("# Profile").AppendLine() |> ignore
        builder.AppendLine("content:") |> ignore
        appendContent builder (state |> AgentState.views |> CurrentViews.profile |> Profile.content)
        builder.ToString()

    let private statusText =
        function
        | GoalStatus.Active -> "active"
        | GoalStatus.Deferred _ -> "deferred"
        | GoalStatus.Completed _ -> "completed"
        | GoalStatus.Retired _ -> "retired"

    let private goalsView state =
        let builder = StringBuilder(header)
        builder.AppendLine("# Goals").AppendLine() |> ignore

        for goal in state |> AgentState.views |> CurrentViews.goals do
            let status = Goal.status goal

            builder.Append("## ").AppendLine(goal |> Goal.id |> GoalId.toText).AppendLine()
            |> ignore

            builder.Append("status: ").AppendLine(statusText status) |> ignore

            match status with
            | GoalStatus.Deferred reason
            | GoalStatus.Retired reason ->
                builder.Append("reason: ").AppendLine(reason |> NonBlankText.text |> ExactText.value |> json)
                |> ignore
            | GoalStatus.Completed(reason, evidence) ->
                builder.Append("reason: ").AppendLine(reason |> NonBlankText.text |> ExactText.value |> json)
                |> ignore

                builder.AppendLine("evidence:") |> ignore
                appendEvidence builder evidence
            | GoalStatus.Active -> ()

            builder.AppendLine("content:") |> ignore
            appendContent builder (Goal.content goal)
            builder.AppendLine() |> ignore

        builder.ToString()

    let private appendMemoryKind (builder: StringBuilder) =
        function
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
                .AppendLine(metadata.uncertainty |> NonBlankText.text |> ExactText.value |> json)
            |> ignore
        | MemoryKind.Summary metadata ->
            builder.AppendLine("kind: summary") |> ignore

            builder.Append("scope: ").AppendLine(metadata.scope |> NonBlankText.text |> ExactText.value |> json)
            |> ignore

            builder
                .Append("known_omissions: ")
                .AppendLine(metadata.knownOmissions |> NonBlankText.text |> ExactText.value |> json)
            |> ignore

    let private memoryView state =
        let builder = StringBuilder(header)
        builder.AppendLine("# Memory").AppendLine() |> ignore

        for memory in state |> AgentState.views |> CurrentViews.memories do
            let body = Memory.body memory

            builder.Append("## ").AppendLine(memory |> Memory.id |> MemoryItemId.toText).AppendLine()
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
            builder.AppendLine() |> ignore

        builder.ToString()

    let private writeAtomic (path: string) (value: string) =
        let directory = parentDirectory path
        Directory.CreateDirectory directory |> ignore

        let staging =
            Path.Combine(directory, "." + fileName path + "." + Guid.NewGuid().ToString("N") + ".tmp")

        try
            do
                use stream =
                    new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None)

                use writer = new StreamWriter(stream, UTF8Encoding(false, true))
                writer.Write value
                writer.Flush()
                stream.Flush true

            File.Move(staging, path, true)
        finally
            if File.Exists staging then
                File.Delete staging

    let private rebuildLatest store =
        AgentStore.readState store
        |> Result.mapError AgentViewsFailure.Store
        |> Result.bind (fun row ->
            Codec.decode<AgentState> row.payload
            |> Result.mapError AgentViewsFailure.StatePayload)
        |> Result.bind (fun state ->
            try
                let directory =
                    Path.Combine(parentDirectory (AgentStore.databasePath store), "views")

                let result =
                    { profilePath = Path.Combine(directory, "profile.md")
                      goalsPath = Path.Combine(directory, "goals.md")
                      memoryPath = Path.Combine(directory, "memory.md") }

                writeAtomic result.profilePath (profileView state)
                writeAtomic result.goalsPath (goalsView state)
                writeAtomic result.memoryPath (memoryView state)
                Ok result
            with
            | :? IOException as failure -> Error(AgentViewsFailure.Storage failure.Message)
            | :? UnauthorizedAccessException as failure -> Error(AgentViewsFailure.Storage failure.Message))

    let internal rebuildState store _ =
        lock gate (fun () -> rebuildLatest store)

    let rebuild store =
        lock gate (fun () -> rebuildLatest store)
