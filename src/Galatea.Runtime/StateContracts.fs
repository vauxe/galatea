namespace Galatea.Runtime

open System
open System.Globalization
open System.IO
open Galatea.Core
open Microsoft.Data.Sqlite

[<RequireQualifiedAccess>]
type StateLimitsError =
    | InvalidContent of ContentValidationError
    | InvalidCurrentViews of CurrentViewsError
    | InvalidEvidenceLimit

type StateLimits =
    private
        { contentValue: ContentLimits
          currentViewsValue: CurrentViewLimits
          maximumEvidenceReferencesValue: int }

module StateLimits =

    let tryCreate content currentViews maximumEvidenceReferences =
        match AgentContent.validate content [] with
        | Error failure -> Error(StateLimitsError.InvalidContent failure)
        | Ok() when currentViews.maxGoals < 0 ->
            Error(StateLimitsError.InvalidCurrentViews(CurrentViewsError.InvalidLimit CurrentViewCollection.Goals))
        | Ok() when currentViews.maxMemoryItems < 0 ->
            Error(
                StateLimitsError.InvalidCurrentViews(CurrentViewsError.InvalidLimit CurrentViewCollection.MemoryItems)
            )
        | Ok() when maximumEvidenceReferences < 1 -> Error StateLimitsError.InvalidEvidenceLimit
        | Ok() ->
            Ok
                { contentValue = content
                  currentViewsValue = currentViews
                  maximumEvidenceReferencesValue = maximumEvidenceReferences }

    let content limits = limits.contentValue
    let currentViews limits = limits.currentViewsValue
    let maximumEvidenceReferences limits = limits.maximumEvidenceReferencesValue

type PendingState =
    private
        { viewsValue: CurrentViews
          threadValue: ThreadContext
          eventValue: AgentEvent
          replyDestinationValue: EventSource }

module PendingState =
    let views state = state.viewsValue
    let thread state = state.threadValue
    let event state = state.eventValue
    let replyDestination state = state.replyDestinationValue

[<RequireQualifiedAccess>]
type StateFailure =
    | MissingEvent
    | EventNotPending
    | InvalidContentReference of ContentFailure
    | CorruptStore of message: string
    | StorageFailure of message: string

type StateError =
    { eventId: EventId
      reason: StateFailure }
