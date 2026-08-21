module Galatea.Runtime.BackupTests

open System
open System.IO
open System.Text.Json
open Expecto
open Galatea.Core
open Galatea.Runtime

let private requireOk label =
    function
    | Ok value -> value
    | Error error -> failtestf "%s failed: %A" label error

let private limits =
    BackupLimits.tryCreate 128_000_000L 128 2_000_000L 64_000_000L 1_000_000L
    |> requireOk "backup limits"

let ``backup restores one validated snapshot with unfinished work and exact content`` () =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-backup-test-" + Guid.NewGuid().ToString("N"))

    let storeDirectory = Path.Combine(root, "store")
    let backupDirectory = Path.Combine(root, "backup")
    let restoredDirectory = Path.Combine(root, "restored")
    Directory.CreateDirectory root |> ignore

    let contentLimits: ContentLimits =
        { maxParts = 8
          maxInlineUtf8Bytes = 16_384L
          maxReferencedBytes = 1024L * 1024L
          maxPreviewUtf8Bytes = 1024L }

    let viewLimits: CurrentViewLimits = { maxGoals = 8; maxMemoryItems = 8 }

    let workLimits = AgentWorkLimits.tryCreate 16 32 8 |> requireOk "work limits"

    let exact value =
        ExactText.tryCreate contentLimits.maxInlineUtf8Bytes value |> requireOk "text"

    let stateContent value =
        StateContent.tryCreate contentLimits [ AgentContent.Text(exact value) ]
        |> requireOk "content"

    let working =
        ExactText.tryCreate 16_384L root
        |> requireOk "working directory"
        |> NonBlankText.tryCreate
        |> requireOk "working directory"

    try
        use store =
            AgentSession.create 8 storeDirectory (exact "profile") working (Instant 1L) contentLimits
            |> requireOk "create store"

        let state = AgentSession.read 8 viewLimits store |> requireOk "state"
        let agent = AgentState.agent state
        let thread = AgentState.defaultThread state
        let bytes = Utf8.encode "retained backup bytes"

        let reference =
            AgentContentStore.publish contentLimits.maxReferencedBytes 2L store "application/octet-stream" bytes
            |> requireOk "publish content"

        let source = EventSource.tryCreate "test" "backup" None |> requireOk "source"
        let eventId = EventId.derive [ "backup-event" ] |> requireOk "event id"

        let event =
            AgentInbox.admit
                contentLimits
                workLimits
                store
                eventId
                thread
                source
                EventKind.Input
                [ AgentContent.Reference reference ]
                3L
            |> requireOk "event admission"

        let operationId =
            OperationId.derive [ "backup-unfinished" ]
            |> requireOk "operation id"
            |> OperationId.toText

        let position = AgentStore.nextPosition store |> requireOk "operation position"

        AgentStore.appendOperation
            store
            { id = operationId
              position = position
              threadId = ThreadId.toText thread
              eventId = event |> AgentEvent.id |> EventId.toText
              subjectId = None
              parentId = None
              parentPosition = None
              kind = OperationKind.Model
              payload = [||]
              detailAvailable = true
              state = OperationState.Ready
              dueAt = None
              createdAt = 4L
              updatedAt = 4L }
        |> requireOk "unfinished operation"

        AgentStore.startAttempt
            store
            { operationId = operationId
              number = 1L
              adapter = "interrupted-model"
              policy = AttemptPolicy.Repeatable
              state = AttemptState.Running
              startedAt = 5L
              completedAt = None }
        |> requireOk "unfinished attempt"

        Backup.create limits store backupDirectory |> requireOk "backup"

        let manifestText = File.ReadAllText(Path.Combine(backupDirectory, "manifest.json"))
        use manifest = JsonDocument.Parse manifestText

        Expect.sequenceEqual
            (manifest.RootElement.EnumerateObject() |> Seq.map _.Name)
            [ "agent_id"; "database"; "content" ]
            "the artifact contains only its identity, database digest, and content catalog"

        let laterId = EventId.derive [ "after-backup" ] |> requireOk "later event id"

        AgentInbox.admit
            contentLimits
            workLimits
            store
            laterId
            thread
            source
            EventKind.Input
            (stateContent "later" |> StateContent.content)
            6L
        |> requireOk "later admission"
        |> ignore

        use restored =
            Backup.restore limits backupDirectory restoredDirectory |> requireOk "restore"

        let restoredState =
            AgentSession.read 8 viewLimits restored |> requireOk "restored state"

        Expect.equal (AgentState.agent restoredState) agent "the agent identity is preserved"

        let status = AgentInspection.read 16 restored |> requireOk "restored status"
        Expect.equal status.eventCounts[EventState.Ready] 1L "the snapshot excludes later input"

        Expect.equal
            (AgentStore.attemptsByOperation restored operationId
             |> requireOk "restored attempts"
             |> List.map _.state)
            [ AttemptState.Running ]
            "unfinished work remains available to startup recovery"

        Expect.sequenceEqual
            (AgentContentStore.read contentLimits.maxReferencedBytes restored reference
             |> requireOk "restored content")
            bytes
            "cataloged content is restored exactly"

        let originalManifest = manifestText
        let expanded = originalManifest.Insert(1, "\"unexpected\":1,")
        File.WriteAllText(Path.Combine(backupDirectory, "manifest.json"), expanded)
        let rejectedManifest = Path.Combine(root, "rejected-manifest")

        match Backup.restore limits backupDirectory rejectedManifest with
        | Error { reason = BackupFailure.InvalidManifest } ->
            Expect.isFalse (Directory.Exists rejectedManifest) "invalid metadata is not published"
        | result -> failtestf "unexpected expanded-manifest result: %A" result

        File.WriteAllText(Path.Combine(backupDirectory, "manifest.json"), originalManifest)

        let contentFile =
            Path.Combine(backupDirectory, "content", reference |> ExactContentRef.digest |> ContentDigest.toText)

        File.WriteAllBytes(contentFile, [| 0uy |])
        let rejectedContent = Path.Combine(root, "rejected-content")

        match Backup.restore limits backupDirectory rejectedContent with
        | Error { reason = BackupFailure.InvalidContent _ } ->
            Expect.isFalse (Directory.Exists rejectedContent) "corrupt content is not published"
        | result -> failtestf "unexpected corrupt-content result: %A" result
    finally
        if Directory.Exists root then
            Directory.Delete(root, true)

let tests =
    testList
        "Galatea.Runtime.BackupTests"
        [ testList
              "integration"
              [ testCase
                    "backup restores one validated snapshot with unfinished work and exact content"
                    ``backup restores one validated snapshot with unfinished work and exact content`` ] ]
