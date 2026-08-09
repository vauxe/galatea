namespace Galatea.Runtime

open System
open System.IO
open Galatea.Core
open Microsoft.Data.Sqlite

type AgentCreation =
    { seed: ExactText
      seedSource: NonBlankText
      defaultWorkingDirectory: NonBlankText
      createdAt: Instant
      contentLimits: ContentLimits }

[<RequireQualifiedAccess>]
type AgentOperation =
    | Create
    | Open
    | Read

[<RequireQualifiedAccess>]
type AgentFailure =
    | InvalidSeed of StateContentError
    | Missing
    | Corrupt of message: string
    | Store of StoreFailure

type AgentError =
    { operation: AgentOperation
      databasePath: string
      reason: AgentFailure }

type Agent =
    private
        { storeValue: Store
          identityValue: AgentId
          defaultThreadValue: ThreadId }

type AgentSnapshot =
    { identity: AgentId
      createdAt: Instant
      seedSource: NonBlankText
      defaultThread: ThreadContext
      profile: Profile
      seedHistory: HistoryCandidate }

module Agent =

    type private StoredSnapshot =
        { agentId: string
          createdAt: int64
          seedSource: string
          seedSourceBytes: int64
          defaultThreadId: string
          threadRevision: int64
          threadPosition: int64
          workingDirectory: string
          workingDirectoryBytes: int64
          profileRevision: int64
          profileContentId: string
          historyId: string
          historyThreadId: string
          historyRevision: int64
          historyRecordedAt: int64
          historySourceKind: string
          historySourceIdentity: string option
          historyKind: string
          historyEventKind: string option
          historyDetailKind: string
          historyContentId: string option
          unavailableReason: string option
          unavailableReasonBytes: int64 option }

    let id agent = agent.identityValue
    let defaultThread agent = agent.defaultThreadValue
    let store agent = agent.storeValue

    let private error (operation: AgentOperation) databasePath (reason: AgentFailure) =
        Error
            { operation = operation
              databasePath = databasePath
              reason = reason }

    let private storeError operation (failure: StoreError) =
        error operation failure.databasePath (AgentFailure.Store failure.reason)

    let private corrupt operation store (failure: exn) =
        error operation (Store.databasePath store) (AgentFailure.Corrupt failure.Message)

    let private parseAgentId value =
        AgentId.tryParse value
        |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid stored agent identity: %A" failure))

    let private parseThreadId value =
        ThreadId.tryParse value
        |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid stored thread identity: %A" failure))

    let private loadHandle operation targetStore =
        try
            use connection = Store.openConnection SqliteOpenMode.ReadOnly targetStore
            use transaction = connection.BeginTransaction(true)

            let count =
                Rows.scalarInt64 connection transaction "SELECT COUNT(*) FROM agents;" []

            if count = 0L then
                error operation (Store.databasePath targetStore) AgentFailure.Missing
            elif count <> 1L then
                invalidOp "agent store has more than one agent"
            else
                use command = connection.CreateCommand()
                command.Transaction <- transaction

                command.CommandText <-
                    "SELECT a.agent_id, a.default_thread_id FROM agents a JOIN threads t ON t.thread_id = a.default_thread_id AND t.agent_id = a.agent_id JOIN profile p ON p.singleton = 1 AND p.agent_id = a.agent_id JOIN resource_usage r ON r.singleton = 1 JOIN scheduler_state s ON s.singleton = 1 JOIN history h ON h.history_position = 1 AND h.thread_id = a.default_thread_id AND h.source_kind = 'agent' AND h.source_identity = a.agent_id AND h.kind = 'state_change' AND h.event_kind IS NULL WHERE a.singleton = 1 AND (SELECT COUNT(*) FROM scheduler_cursors) = 4;"

                use reader = command.ExecuteReader()

                if not (reader.Read()) then
                    invalidOp "agent bootstrap is incomplete"

                let handle =
                    { storeValue = targetStore
                      identityValue = parseAgentId (reader.GetString(0))
                      defaultThreadValue = parseThreadId (reader.GetString(1)) }

                if reader.Read() then
                    invalidOp "agent store has duplicate bootstrap rows"

                transaction.Commit()
                Ok handle
        with
        | :? InvalidOperationException as failure -> corrupt operation targetStore failure
        | :? SqliteException as failure -> corrupt operation targetStore failure
        | :? IOException as failure -> corrupt operation targetStore failure
        | :? UnauthorizedAccessException as failure -> corrupt operation targetStore failure

    let openExisting directory =
        match Store.openExisting directory with
        | Error failure -> storeError AgentOperation.Open failure
        | Ok targetStore -> loadHandle AgentOperation.Open targetStore

    let private deriveIdentity kind derive material =
        derive material
        |> Result.defaultWith (fun failure -> invalidOp (sprintf "could not derive %s identity: %A" kind failure))

    let private insertInitialState targetStore creation agentId threadId historyId seedContent =
        use connection = Store.openConnection SqliteOpenMode.ReadWrite targetStore
        use transaction = connection.BeginTransaction(false)
        let seedParts = StateContent.content seedContent
        let contentId = Canonical.contentId seedParts
        Rows.insertContent connection transaction creation.contentLimits contentId seedParts
        let (Instant createdAt) = creation.createdAt
        let seedSource = NonBlankText.text creation.seedSource
        let workingDirectory = NonBlankText.text creation.defaultWorkingDirectory

        let initialRetainedUnits =
            256L
            + int64 (Utf8.byteCount (AgentId.toText agentId))
            + int64 (Utf8.byteCount (ThreadId.toText threadId))
            + int64 (Utf8.byteCount (HistoryId.toText historyId))
            + int64 (Utf8.byteCount contentId)
            + ExactText.utf8ByteLength creation.seed
            + ExactText.utf8ByteLength seedSource
            + ExactText.utf8ByteLength workingDirectory

        Rows.execute
            connection
            transaction
            "INSERT INTO agents(singleton, agent_id, created_at, seed_source, seed_source_utf8_bytes, default_thread_id) VALUES (1, @agent_id, @created_at, @seed_source, @seed_source_utf8_bytes, @default_thread_id);"
            [ "@agent_id", box (AgentId.toText agentId)
              "@created_at", box createdAt
              "@seed_source", box (ExactText.value seedSource)
              "@seed_source_utf8_bytes", box (ExactText.utf8ByteLength seedSource)
              "@default_thread_id", box (ThreadId.toText threadId) ]
        |> ignore

        Rows.execute
            connection
            transaction
            "INSERT INTO threads(thread_id, agent_id, revision, event_position, history_count, working_directory, working_directory_utf8_bytes) VALUES (@thread_id, @agent_id, 0, 0, 1, @working_directory, @working_directory_utf8_bytes);"
            [ "@thread_id", box (ThreadId.toText threadId)
              "@agent_id", box (AgentId.toText agentId)
              "@working_directory", box (ExactText.value workingDirectory)
              "@working_directory_utf8_bytes", box (ExactText.utf8ByteLength workingDirectory) ]
        |> ignore

        Rows.execute
            connection
            transaction
            "INSERT INTO profile(singleton, agent_id, revision, content_id) VALUES (1, @agent_id, 0, @content_id);"
            [ "@agent_id", box (AgentId.toText agentId); "@content_id", box contentId ]
        |> ignore

        Rows.execute
            connection
            transaction
            "INSERT INTO history(history_position, history_id, thread_id, revision, recorded_at, source_kind, source_identity, source_adapter, source_channel, source_principal, source_assurance, kind, event_kind, detail_kind, content_id, unavailable_reason, unavailable_reason_utf8_bytes) VALUES (1, @history_id, @thread_id, 0, @recorded_at, 'agent', @agent_id, NULL, NULL, NULL, NULL, 'state_change', NULL, 'available', @content_id, NULL, NULL);"
            [ "@history_id", box (HistoryId.toText historyId)
              "@thread_id", box (ThreadId.toText threadId)
              "@recorded_at", box createdAt
              "@agent_id", box (AgentId.toText agentId)
              "@content_id", box contentId ]
        |> ignore

        Rows.execute
            connection
            transaction
            "INSERT INTO resource_usage(singleton, ordinary_admission_units, retained_record_units, open_reserve_units, protected_reserve_units) VALUES (1, 0, @retained_units, 0, 0);"
            [ "@retained_units", box initialRetainedUnits ]
        |> ignore

        for kind in [ "disclosure"; "time"; "retry"; "spend" ] do
            Rows.execute
                connection
                transaction
                "INSERT INTO resource_balances(resource_kind, consumed_units, ordinary_reserved_units, recovery_reserved_units) VALUES (@resource_kind, 0, 0, 0);"
                [ "@resource_kind", box kind ]
            |> ignore

        Rows.execute
            connection
            transaction
            "INSERT INTO dispatcher_state(singleton, generation, owner, owner_utf8_bytes, status, acquired_at, fenced_at) VALUES (1, 0, NULL, NULL, 'vacant', NULL, NULL);"
            []
        |> ignore

        Rows.execute
            connection
            transaction
            "INSERT INTO scheduler_state(singleton, turn_number, last_kind) VALUES (1, 0, NULL);"
            []
        |> ignore

        for kind in [ "event"; "action"; "reminder"; "recovery" ] do
            Rows.execute
                connection
                transaction
                "INSERT INTO scheduler_cursors(work_kind, last_position, last_identity, ceiling_position, ceiling_identity) VALUES (@work_kind, 0, '', 0, '');"
                [ "@work_kind", box kind ]
            |> ignore

        transaction.Commit()

    let create directory creation =
        let databasePath =
            Path.Combine((if isNull directory then "" else directory), "state.sqlite")

        match StateContent.tryCreate creation.contentLimits [ AgentContent.Text creation.seed ] with
        | Error failure -> error AgentOperation.Create databasePath (AgentFailure.InvalidSeed failure)
        | Ok seedContent ->
            let material = Guid.NewGuid().ToString("N")
            let agentId = deriveIdentity "agent" AgentId.derive [ "created"; material ]

            let threadId =
                deriveIdentity "thread" ThreadId.derive [ AgentId.toText agentId; "default" ]

            let historyId =
                deriveIdentity "history" HistoryId.derive [ AgentId.toText agentId; "seed-profile" ]

            match
                Store.createWith
                    (fun targetStore -> insertInitialState targetStore creation agentId threadId historyId seedContent)
                    directory
            with
            | Error failure -> storeError AgentOperation.Create failure
            | Ok targetStore ->
                Ok
                    { storeValue = targetStore
                      identityValue = agentId
                      defaultThreadValue = threadId }

    let private storedExactText byteLength value =
        ExactText.tryCreate byteLength value
        |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid stored text: %A" failure))

    let private storedNonBlank byteLength value =
        storedExactText byteLength value
        |> NonBlankText.tryCreate
        |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid stored non-blank text: %A" failure))

    let readSnapshot contentLimits agent =
        try
            use connection = Store.openConnection SqliteOpenMode.ReadOnly agent.storeValue
            use transaction = connection.BeginTransaction(true)
            use command = connection.CreateCommand()
            command.Transaction <- transaction

            command.CommandText <-
                "SELECT a.agent_id, a.created_at, a.seed_source, a.seed_source_utf8_bytes, a.default_thread_id, t.revision, t.event_position, t.working_directory, t.working_directory_utf8_bytes, p.revision, p.content_id, h.history_id, h.thread_id, h.revision, h.recorded_at, h.source_kind, h.source_identity, h.kind, h.event_kind, h.detail_kind, h.content_id, h.unavailable_reason, h.unavailable_reason_utf8_bytes FROM agents a JOIN threads t ON t.thread_id = a.default_thread_id AND t.agent_id = a.agent_id JOIN profile p ON p.singleton = 1 AND p.agent_id = a.agent_id JOIN history h ON h.history_position = 1 WHERE a.singleton = 1;"

            use reader = command.ExecuteReader()

            if not (reader.Read()) then
                invalidOp "agent bootstrap is incomplete"

            let optionalString index =
                if reader.IsDBNull index then
                    None
                else
                    Some(reader.GetString index)

            let optionalInt64 index =
                if reader.IsDBNull index then
                    None
                else
                    Some(reader.GetInt64 index)

            let stored =
                { agentId = reader.GetString(0)
                  createdAt = reader.GetInt64(1)
                  seedSource = reader.GetString(2)
                  seedSourceBytes = reader.GetInt64(3)
                  defaultThreadId = reader.GetString(4)
                  threadRevision = reader.GetInt64(5)
                  threadPosition = reader.GetInt64(6)
                  workingDirectory = reader.GetString(7)
                  workingDirectoryBytes = reader.GetInt64(8)
                  profileRevision = reader.GetInt64(9)
                  profileContentId = reader.GetString(10)
                  historyId = reader.GetString(11)
                  historyThreadId = reader.GetString(12)
                  historyRevision = reader.GetInt64(13)
                  historyRecordedAt = reader.GetInt64(14)
                  historySourceKind = reader.GetString(15)
                  historySourceIdentity = optionalString 16
                  historyKind = reader.GetString(17)
                  historyEventKind = optionalString 18
                  historyDetailKind = reader.GetString(19)
                  historyContentId = optionalString 20
                  unavailableReason = optionalString 21
                  unavailableReasonBytes = optionalInt64 22 }

            if reader.Read() then
                invalidOp "agent store has duplicate agent snapshots"

            reader.Close()

            let identity = parseAgentId stored.agentId
            let defaultThreadId = parseThreadId stored.defaultThreadId

            if identity <> agent.identityValue || defaultThreadId <> agent.defaultThreadValue then
                invalidOp "agent handle no longer matches the store"

            let threadRevision =
                Revision.tryCreate stored.threadRevision
                |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid thread revision: %A" failure))

            let threadPosition =
                EventPosition.tryCreate stored.threadPosition
                |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid thread position: %A" failure))

            let thread =
                ThreadContext.create
                    defaultThreadId
                    threadRevision
                    threadPosition
                    (storedNonBlank stored.workingDirectoryBytes stored.workingDirectory)

            let profileRevision =
                Revision.tryCreate stored.profileRevision
                |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid profile revision: %A" failure))

            let profileContent =
                Rows.loadContent connection transaction contentLimits stored.profileContentId
                |> StateContent.tryCreate contentLimits
                |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid stored profile: %A" failure))

            let historyId =
                HistoryId.tryParse stored.historyId
                |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid seed history identity: %A" failure))

            let historyThread = parseThreadId stored.historyThreadId

            if historyThread <> defaultThreadId then
                invalidOp "the recorded seed does not belong to the default thread"

            let historyRevision =
                Revision.tryCreate stored.historyRevision
                |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid history revision: %A" failure))

            if
                not (String.Equals(stored.historySourceKind, "agent", StringComparison.Ordinal))
                || (stored.historySourceIdentity |> Option.map parseAgentId) <> Some identity
                || not (String.Equals(stored.historyKind, "state_change", StringComparison.Ordinal))
                || stored.historyEventKind.IsSome
            then
                invalidOp "the first history record is not the recorded seed"

            let historyDetail =
                match
                    stored.historyDetailKind,
                    stored.historyContentId,
                    stored.unavailableReason,
                    stored.unavailableReasonBytes
                with
                | "available", Some contentId, None, None ->
                    Rows.loadContent connection transaction contentLimits contentId
                    |> StateContent.tryCreate contentLimits
                    |> Result.defaultWith (fun failure ->
                        invalidOp (sprintf "invalid seed history content: %A" failure))
                    |> HistoryDetail.Available
                | "unavailable", None, Some reason, Some reasonBytes ->
                    storedNonBlank reasonBytes reason |> HistoryDetail.Unavailable
                | _ -> invalidOp "the stored seed history detail is inconsistent"

            let seedHistory =
                HistoryCandidate.create
                    historyId
                    historyThread
                    (HistoryPosition.tryCreate 1L
                     |> Result.defaultWith (fun failure -> invalidOp (sprintf "%A" failure)))
                    historyRevision
                    (Instant stored.historyRecordedAt)
                    (HistorySource.Agent identity)
                    HistoryCandidateKind.StateChange
                    historyDetail

            let snapshot =
                { identity = identity
                  createdAt = Instant stored.createdAt
                  seedSource = storedNonBlank stored.seedSourceBytes stored.seedSource
                  defaultThread = thread
                  profile = Profile.create profileRevision profileContent
                  seedHistory = seedHistory }

            transaction.Commit()
            Ok snapshot
        with
        | :? InvalidOperationException as failure -> corrupt AgentOperation.Read agent.storeValue failure
        | :? SqliteException as failure -> corrupt AgentOperation.Read agent.storeValue failure
        | :? IOException as failure -> corrupt AgentOperation.Read agent.storeValue failure
        | :? UnauthorizedAccessException as failure -> corrupt AgentOperation.Read agent.storeValue failure
