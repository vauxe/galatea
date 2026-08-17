module Galatea.Runtime.BackupTests

open System
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Core
open Galatea.Runtime
open Galatea.Runtime.OperationTests
open Microsoft.Data.Sqlite

let private requireOk label =
    function
    | Ok value -> value
    | Error failure -> failtestf "%s failed: %A" label failure

let private exact value =
    ExactText.tryCreate contentLimits.maxInlineUtf8Bytes value
    |> requireOk "exact text"

let private nonBlank value =
    exact value |> NonBlankText.tryCreate |> requireOk "non-blank text"

let private admissionLimits =
    AdmissionLimits.tryCreate contentLimits 32 32 100_000_000L 1_000_000L
    |> requireOk "admission limits"

let private reminderLimits =
    ReminderLimits.tryCreate admissionLimits 8 4096L |> requireOk "reminder limits"

let private collectionLimits =
    ContentCollectionLimits.tryCreate 32 32 128 |> requireOk "collection limits"

let private backupLimits =
    BackupLimits.tryCreate 128_000_000L 128 2_000_000L 64_000_000L 1_000_000L
    |> requireOk "backup limits"

let private tempPath label =
    Path.Combine(Path.GetTempPath(), "galatea-backup-test-" + label + "-" + Guid.NewGuid().ToString("N"))

let private acquire agent =
    let owner = DispatcherOwner.tryCreate "backup-test" |> requireOk "dispatcher owner"

    Dispatcher.acquire agent owner CancellationToken.None
    |> fun work -> work.GetAwaiter().GetResult()
    |> requireOk "dispatcher acquisition"

let private fence dispatcher =
    Dispatcher.fence dispatcher
    |> fun work -> work.GetAwaiter().GetResult()
    |> requireOk "dispatcher fence"

let private admit agent identity content at =
    let source = EventSource.tryCreate "test" "backup" None |> requireOk "event source"

    let occurrence: EventOccurrence =
        { upstreamIdentity = UpstreamIdentity.tryCreate identity |> requireOk "upstream identity"
          thread = Agent.defaultThread agent
          source = source
          kind = EventKind.Input
          content = content
          admittedAt = at }

    Admission.admit admissionLimits agent occurrence
    |> requireOk "event admission"
    |> AdmissionResult.event

let private readIds agent sql =
    use connection = Store.openConnection SqliteOpenMode.ReadOnly (Agent.store agent)

    use command = connection.CreateCommand()
    command.CommandText <- sql
    use reader = command.ExecuteReader()
    let values = ResizeArray<string>()

    while reader.Read() do
        values.Add(reader.GetString 0)

    List.ofSeq values

let private identities agent =
    readIds agent "SELECT event_id FROM events ORDER BY event_id;",
    readIds agent "SELECT action_id FROM actions ORDER BY action_id;",
    readIds agent "SELECT reminder_id FROM reminders ORDER BY reminder_id;"

let ``backup pins one snapshot and restore validates it before preserving unfinished work`` () =
    let agent, actions =
        createToolActionsFor [ "create reminder"; "unfinished action"; "peer-shaped action" ]

    AuthorityGate.setRestriction agent "test-authority" RestrictionDecision.Allowed (digest "c") (Instant 30L)
    |> requireOk "authority restriction"
    |> ignore

    let dispatcher = acquire agent

    let reminder =
        try
            let authorization =
                { attemptSpec ConflictScope.broad None with
                    authorizedAt = Instant 31L }

            let attempt =
                AuthorityGate.authorizeAction contentLimits dispatcher actions[0] authorization
                |> requireOk "reminder authorization"
                |> ActionAttemptRecord.attempt

            let schedule =
                ReminderSchedule.resolve (Instant 31L) (ReminderScheduleRequest.Absolute(Instant 10_000L))
                |> requireOk "reminder schedule"

            Reminders.create
                reminderLimits
                dispatcher
                attempt
                { schedule = schedule
                  content = content "durable reminder"
                  createdAt = Instant 31L }
            |> requireOk "reminder creation"
            |> ReminderCreateResult.reminder
        finally
            fence dispatcher

    let exactBytes = Utf8.encode "backup exact content"

    let exactReference =
        Content.publish contentLimits.maxReferencedBytes (Agent.store agent) "application/octet-stream" exactBytes
        |> requireOk "exact content publication"

    let retainedEvent =
        admit agent "retained-reference" [ AgentContent.Reference exactReference ] (Instant 32L)

    let expectedAgent = Agent.id agent
    let expectedEvents, expectedActions, expectedReminders = identities agent
    Expect.contains expectedEvents (retainedEvent |> AgentEvent.id |> EventId.toText) "the snapshot input is durable"
    Expect.contains expectedReminders (reminder |> Reminder.id |> ReminderId.toText) "the reminder is durable"

    let interrupted = tempPath "interrupted"

    match Backup.createWithObserver backupLimits agent interrupted (fun () -> raise (IOException "stop")) with
    | Error _ -> Expect.isFalse (Directory.Exists interrupted) "an interrupted backup publishes no destination"
    | Ok _ -> failtest "the injected backup interruption unexpectedly succeeded"

    let backup = tempPath "artifact"
    use pinned = new ManualResetEventSlim(false)
    use release = new ManualResetEventSlim(false)

    let backupWork =
        Task.Run(fun () ->
            Backup.createWithObserver backupLimits agent backup (fun () ->
                pinned.Set()
                release.Wait()))

    Expect.isTrue (pinned.Wait(TimeSpan.FromSeconds 2.0)) "backup establishes its source snapshot"

    let collectionWork =
        Task.Run(fun () -> Content.collect collectionLimits (Agent.store agent))

    Thread.Sleep 100
    Expect.isFalse collectionWork.IsCompleted "collection waits behind the backup content pin"
    release.Set()
    backupWork.GetAwaiter().GetResult() |> requireOk "backup creation" |> ignore

    let manifest = File.ReadAllText(Path.Combine(backup, "manifest.json"))

    use manifestDocument = JsonDocument.Parse manifest

    Expect.sequenceEqual
        (manifestDocument.RootElement.EnumerateObject() |> Seq.map _.Name)
        [ "format"; "agent_id"; "database"; "content" ]
        "the manifest publishes the exact current field set"

    let expandedManifest =
        manifest.Replace("\"agent_id\":", "\"unexpected\":1,\"agent_id\":", StringComparison.Ordinal)

    Expect.notEqual expandedManifest manifest "the fixture adds an unknown field"
    File.WriteAllText(Path.Combine(backup, "manifest.json"), expandedManifest)
    let expandedRestore = tempPath "expanded-manifest"

    match Backup.restore backupLimits (Instant 49L) backup expandedRestore with
    | Error { reason = BackupFailure.InvalidManifest } ->
        Expect.isFalse (Directory.Exists expandedRestore) "an invalid manifest is not published"
    | Error failure -> failtestf "expected an invalid manifest, got %A" failure.reason
    | Ok _ -> failtest "a manifest with an unknown field unexpectedly restored"

    File.WriteAllText(Path.Combine(backup, "manifest.json"), manifest)

    collectionWork.GetAwaiter().GetResult()
    |> requireOk "collection after backup"
    |> ignore

    admit agent "after-backup" [ AgentContent.Text(exact "later input") ] (Instant 40L)
    |> ignore

    let restoredDirectory = tempPath "restored"

    let restored =
        Backup.restore backupLimits (Instant 50L) backup restoredDirectory
        |> requireOk "validated restore"

    Expect.equal (Agent.id restored) expectedAgent "restore preserves the agent identity"

    let restoredEvents, restoredActions, restoredReminders = identities restored
    Expect.sequenceEqual restoredEvents expectedEvents "restore contains exactly the snapshot event identities"
    Expect.sequenceEqual restoredActions expectedActions "restore preserves unfinished action identities"
    Expect.sequenceEqual restoredReminders expectedReminders "restore preserves reminder identities"

    Content.validate contentLimits.maxReferencedBytes (Agent.store restored) exactReference
    |> requireOk "restored exact content"

    let restoredDispatcher = acquire restored
    fence restoredDispatcher

    let corruptFile =
        Path.Combine(backup, "content", exactReference |> ExactContentRef.digest |> ContentDigest.toText)

    File.WriteAllBytes(corruptFile, [| 0uy |])
    let rejectedDirectory = tempPath "rejected"

    match Backup.restore backupLimits (Instant 60L) backup rejectedDirectory with
    | Error { reason = BackupFailure.InvalidContent _ } ->
        Expect.isFalse (Directory.Exists rejectedDirectory) "invalid content fails before publishing a store"
    | Error failure -> failtestf "expected invalid backup content, got %A" failure.reason
    | Ok _ -> failtest "corrupt backup content unexpectedly restored"

let tests =
    testList
        "Galatea.Runtime.BackupTests"
        [ testList
              "integration"
              [ testCase
                    "backup pins one snapshot and restore validates it before preserving unfinished work"
                    ``backup pins one snapshot and restore validates it before preserving unfinished work`` ] ]
