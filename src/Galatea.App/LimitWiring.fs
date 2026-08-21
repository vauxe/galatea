namespace Galatea.App

open Galatea.Core
open Galatea.Runtime

type internal ResolvedLimits =
    { content: ContentLimits
      currentViews: CurrentViewLimits
      work: AgentWorkLimits
      maximumContextUtf8Bytes: int64
      maximumHistoryFacts: int
      retention: RetentionLimits
      decision: DecisionLimits
      providerResponseBytes: int
      modelEnvelopeBytes: int64
      modelAttemptMilliseconds: int
      operationAttemptMilliseconds: int
      maximumToolDescriptionBytes: int64
      maximumToolSchemaBytes: int64 }

module internal LimitWiring =

    let instruction =
        "Decide one complete atomic transition from the current event and selected state."

    let internal resolveLimits settings =
        let requiredInlineBytes =
            max (int64 (Utf8.byteCount instruction)) (int64 (Utf8.byteCount DecisionProjection.format))

        if settings.maximumInlineUtf8Bytes < requiredInlineBytes then
            Error(sprintf "max_inline_bytes must be at least %d for the runtime prompts" requiredInlineBytes)
        else
            AgentWorkLimits.tryCreate
                settings.maximumPendingEvents
                settings.maximumActiveOperations
                settings.maximumReminders
            |> Result.mapError (sprintf "invalid work limit: %A")
            |> Result.map (fun work ->
                { content =
                    { maxParts = 16
                      maxInlineUtf8Bytes = settings.maximumInlineUtf8Bytes
                      maxReferencedBytes = settings.maximumReferencedBytes
                      maxPreviewUtf8Bytes = min 4096L settings.maximumInlineUtf8Bytes }
                  currentViews =
                    { maxGoals = settings.maximumGoals
                      maxMemoryItems = settings.maximumMemories }
                  work = work
                  maximumContextUtf8Bytes = settings.maximumContextUtf8Bytes
                  maximumHistoryFacts = settings.maximumHistoryFacts
                  retention =
                    { retainedPositions = settings.retainedHistoryPositions
                      maximumRowsPerPass = 256
                      maximumScannedRows = 100_000
                      maximumContentObjectsPerPass = 128
                      maximumOrphanFilesPerPass = 128 }
                  decision = { maxEffects = settings.maximumEffects }
                  providerResponseBytes = settings.maximumProviderResponseBytes
                  modelEnvelopeBytes = settings.maximumModelEnvelopeBytes
                  modelAttemptMilliseconds = settings.modelAttemptMilliseconds
                  operationAttemptMilliseconds = settings.operationAttemptMilliseconds
                  maximumToolDescriptionBytes = 8192L
                  maximumToolSchemaBytes = 65_536L })
