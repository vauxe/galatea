namespace Galatea.App

open System
open System.Globalization
open System.IO
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime
open Galatea.App.ProviderProtocol

type internal ResolvedLimits =
    { content: ContentLimits
      state: StateLimits
      threads: ThreadLimits
      admission: AdmissionLimits
      loop: LoopLimits
      reminders: ReminderLimits
      scheduler: SchedulerLimits
      work: WorkLimits
      contextSelection: ContextSelectionLimits
      collection: ContentCollectionLimits
      contextCapacity: ContextCapacity
      proposal: ProposalLimits
      publication: ToolPublicationLimits
      actionAttempts: ActionAttemptLimits
      actionResources: ActionResourceLimits
      actionReservation: ActionReservation
      outputAttempts: ActionAttemptLimits
      outputReservation: ActionReservation
      status: StatusLimits
      recall: RecallLimits
      localFiles: LocalFileLimits
      shell: ShellWorkerLimits
      subagents: SubagentLimits
      providerResponseBytes: int
      modelEnvelopeBytes: int64
      modelAttemptMilliseconds: int64 }

module internal LimitWiring =

    let internal failure label value =
        Result.mapError (fun issue -> sprintf "%s is invalid: %A" label issue) value

    let internal outputPolicy (limits: ResolvedLimits) adapter authority credential implementationName =
        let bytes = Utf8.encode implementationName

        ContentDigest.compute bytes.LongLength bytes
        |> failure "output implementation digest"
        |> Result.bind (fun implementation ->
            ActionBinding.tryCreate adapter implementation authority credential
            |> failure "output binding")
        |> Result.bind (fun binding ->
            OutputPolicy.tryCreate binding limits.outputAttempts limits.actionResources limits.outputReservation
            |> failure "output policy")

    let internal resolveLimits (settings: LimitSettings) =
        let content: ContentLimits =
            { maxParts = 16
              maxInlineUtf8Bytes = settings.maximumInlineUtf8Bytes
              maxReferencedBytes = settings.maximumReferencedBytes
              maxPreviewUtf8Bytes = min 4096L settings.maximumInlineUtf8Bytes }

        let resource maximum protectedUnits =
            ResourceLimit.tryCreate maximum protectedUnits |> failure "resource limit"

        let disclosure = resource 10_000_000_000L 100_000_000L
        let time = resource 31_536_000_000L 3_600_000L
        let retry = resource 10_000L 100L
        let spend = resource 1_000_000_000_000L 10_000_000L

        let state =
            StateLimits.tryCreate content { maxGoals = 64; maxMemoryItems = 256 } 64
            |> failure "state limits"

        let threads =
            ThreadLimits.tryCreate 16_384L settings.totalCapacityUnits
            |> failure "thread limits"

        let admission =
            AdmissionLimits.tryCreate
                content
                settings.maximumPendingEvents
                settings.maximumThreads
                settings.totalCapacityUnits
                settings.recoveryReserveUnits
            |> failure "admission limits"

        let modelResources =
            match disclosure, time, retry, spend with
            | Ok disclosure, Ok time, Ok retry, Ok spend ->
                ModelResourceLimits.tryCreate
                    disclosure
                    time
                    retry
                    spend
                    settings.modelAttemptMilliseconds
                    1_000_000L
                    4L
                |> failure "model resource limits"
            | Error issue, _, _, _
            | _, Error issue, _, _
            | _, _, Error issue, _
            | _, _, _, Error issue -> Error issue

        let actionResources =
            match disclosure, time, retry, spend with
            | Ok disclosure, Ok time, Ok retry, Ok spend ->
                ActionResourceLimits.tryCreate disclosure time retry spend settings.actionAttemptMilliseconds 1_000_000L
                |> failure "action resource limits"
            | Error issue, _, _, _
            | _, Error issue, _, _
            | _, _, Error issue, _
            | _, _, _, Error issue -> Error issue

        match state, threads, admission, modelResources, actionResources with
        | Ok state, Ok threads, Ok admission, Ok modelResources, Ok actionResources ->
            let callCapacity =
                ModelCallCapacity.tryCreate settings.totalCapacityUnits modelResources
                |> failure "model call capacity"

            let resultBytes = settings.maximumInlineUtf8Bytes
            let runningHandleBytes = min 16_384L resultBytes
            let reservationTotal = resultBytes * 3L

            let attempts =
                ActionAttemptLimits.tryCreate resultBytes runningHandleBytes 16L 4L
                |> failure "action attempt limits"

            let reservation =
                ActionReservation.tryCreate reservationTotal resultBytes resultBytes
                |> failure "action reservation"

            let outputResultBytes = min 4096L settings.maximumInlineUtf8Bytes

            let outputAttempts =
                ActionAttemptLimits.tryCreate outputResultBytes 0L 0L 0L
                |> failure "output attempt limits"

            let outputReservation =
                ActionReservation.tryCreate (outputResultBytes + 4096L) (outputResultBytes + 4096L) 0L
                |> failure "output reservation"

            let contextCapacity =
                ContextCapacity.tryCreate
                    settings.maximumContextUnits
                    settings.availableContextUnits
                    settings.responseReserveUnits
                    settings.contextRecoveryReserveUnits
                    512
                |> failure "context capacity"

            match callCapacity, attempts, reservation, outputAttempts, outputReservation, contextCapacity with
            | Ok callCapacity, Ok attempts, Ok reservation, Ok outputAttempts, Ok outputReservation, Ok contextCapacity ->
                let loop =
                    LoopLimits.tryCreate
                        state
                        callCapacity
                        settings.maximumModelEnvelopeBytes
                        (min 4096L settings.maximumInlineUtf8Bytes)
                    |> failure "loop limits"

                let reminders =
                    ReminderLimits.tryCreate admission settings.maximumReminders 16_384L
                    |> failure "reminder limits"

                let scheduler = SchedulerLimits.tryCreate 1024 4096L |> failure "scheduler limits"

                let work = WorkLimits.tryCreate 1024 |> failure "work limits"

                let contextSelection =
                    ContextSelectionLimits.tryCreate 256 |> failure "context selection limits"

                let collection =
                    ContentCollectionLimits.tryCreate 256 256 4096
                    |> failure "content collection limits"

                let publication =
                    ToolPublicationLimits.tryCreate 8192L 65_536L
                    |> failure "tool publication limits"

                let status =
                    StatusLimits.tryCreate 64 admission actionResources |> failure "status limits"

                let recall = RecallLimits.tryCreate 128 16_384L 16 |> failure "recall limits"

                let localFiles =
                    LocalFileLimits.tryCreate
                        16_384L
                        (min settings.maximumReferencedBytes (16L * 1024L * 1024L))
                        100_000
                        (64L * 1024L * 1024L)
                        10_000
                        128
                        (min 4096L settings.maximumInlineUtf8Bytes)
                        64
                        1024
                        settings.maximumInlineUtf8Bytes
                    |> failure "local file limits"

                let observationBytes =
                    max 1 (int (min 32_768L (settings.maximumInlineUtf8Bytes - 2049L)))

                let shell =
                    ShellWorkerLimits.tryCreate
                        (min 65_536L settings.maximumInlineUtf8Bytes)
                        (min 65_536L settings.maximumInlineUtf8Bytes)
                        (min settings.maximumReferencedBytes (16L * 1024L * 1024L))
                        observationBytes
                        30_000
                        86_400_000L
                        4096L
                        64
                    |> failure "shell limits"

                let subagents =
                    SubagentLimits.tryCreate
                        admission
                        threads
                        settings.maximumSubagents
                        settings.maximumTools
                        16
                        4
                        4
                        settings.modelAttemptMilliseconds
                        256
                    |> failure "subagent limits"

                match
                    loop,
                    reminders,
                    scheduler,
                    work,
                    contextSelection,
                    collection,
                    publication,
                    status,
                    recall,
                    localFiles,
                    shell,
                    subagents
                with
                | Ok loop,
                  Ok reminders,
                  Ok scheduler,
                  Ok work,
                  Ok contextSelection,
                  Ok collection,
                  Ok publication,
                  Ok status,
                  Ok recall,
                  Ok localFiles,
                  Ok shell,
                  Ok subagents ->
                    Ok
                        { content = content
                          state = state
                          threads = threads
                          admission = admission
                          loop = loop
                          reminders = reminders
                          scheduler = scheduler
                          work = work
                          contextSelection = contextSelection
                          collection = collection
                          contextCapacity = contextCapacity
                          proposal =
                            { maxStateChanges = 32
                              maxActions = 16 }
                          publication = publication
                          actionAttempts = attempts
                          actionResources = actionResources
                          actionReservation = reservation
                          outputAttempts = outputAttempts
                          outputReservation = outputReservation
                          status = status
                          recall = recall
                          localFiles = localFiles
                          shell = shell
                          subagents = subagents
                          providerResponseBytes = settings.maximumProviderResponseBytes
                          modelEnvelopeBytes = settings.maximumModelEnvelopeBytes
                          modelAttemptMilliseconds = settings.modelAttemptMilliseconds }
                | values -> Error(sprintf "runtime limit set is inconsistent: %A" values)
            | values -> Error(sprintf "runtime capacity set is inconsistent: %A" values)
        | values -> Error(sprintf "resource set is inconsistent: %A" values)
