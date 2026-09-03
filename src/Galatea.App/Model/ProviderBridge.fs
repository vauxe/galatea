namespace Galatea.App

open System
open System.Text.Json
open System.Text.Json.Serialization
open Galatea.Core
open Galatea.Runtime
open Galatea.App.ProviderProtocol

[<RequireQualifiedAccess>]
type ProviderBridgeFailure =
    | InvalidEnvelopeLimit
    | ReservedToolName

module ProviderBridge =

    let private serializerOptions =
        let options = JsonSerializerOptions()
        options.UnmappedMemberHandling <- JsonUnmappedMemberHandling.Disallow
        options.Converters.Add(JsonFSharpConverter())
        options

    let tryCreate
        (clock: unit -> int64)
        contentLimits
        decisionLimits
        maximumEnvelopeBytes
        publications
        (client: ModelClient)
        =
        let content value =
            match ExactText.tryCreate contentLimits.maxInlineUtf8Bytes value with
            | Error error -> Error(sprintf "%A" error)
            | Ok text ->
                AgentContent.tryCreate contentLimits [ Galatea.Core.ContentPart.Text text ]
                |> Result.mapError (sprintf "%A")

        let problem value =
            content value
            |> Result.defaultWith (fun _ ->
                content "model adapter failed to retain its diagnostic"
                |> Result.defaultWith (fun error -> invalidOp (sprintf "%A" error)))
            |> Problem.create

        let evidenceContent (bytes: byte[]) =
            try
                bytes |> Utf8.decode |> content |> Result.mapError (sprintf "%A")
            with :? Text.DecoderFallbackException as failure ->
                Error failure.Message

        let retryAt (delay: TimeSpan) =
            let milliseconds = int64 (Math.Ceiling delay.TotalMilliseconds)
            let now = clock ()

            if now > Int64.MaxValue - milliseconds then
                Instant Int64.MaxValue
            else
                Instant(now + milliseconds)

        if maximumEnvelopeBytes <= 0L || maximumEnvelopeBytes > int64 Array.MaxLength then
            Error ProviderBridgeFailure.InvalidEnvelopeLimit
        elif
            publications
            |> List.exists (fun publication ->
                publication
                |> ToolPublication.contract
                |> ToolContractKey.name
                |> NonBlankText.text
                |> ExactText.value
                |> DecisionProjection.isReservedToolName)
        then
            Error ProviderBridgeFailure.ReservedToolName
        else
            let decide attempt context cancellation =
                task {
                    let projection =
                        ModelFrameProjection.create (AttemptId.toText attempt.attemptId) publications context

                    match! client.respond projection.frame cancellation with
                    | ModelCallOutcome.Refused detail -> return CallOutcome.Refused(problem detail)
                    | ModelCallOutcome.Failed detail -> return CallOutcome.Failed(problem detail)
                    | ModelCallOutcome.RetryAfter(delay, detail) when delay < TimeSpan.Zero ->
                        return CallOutcome.Failed(problem ("provider returned a negative retry delay: " + detail))
                    | ModelCallOutcome.RetryAfter(delay, detail) ->
                        return CallOutcome.RetryAt(retryAt delay, problem detail)
                    | ModelCallOutcome.Indeterminate detail -> return CallOutcome.Indeterminate(problem detail)
                    | ModelCallOutcome.Returned response ->
                        let evidenceBytes = JsonSerializer.SerializeToUtf8Bytes(response, serializerOptions)

                        if evidenceBytes.LongLength > maximumEnvelopeBytes then
                            return CallOutcome.Failed(problem "provider response exceeded its limit")
                        else
                            match evidenceContent evidenceBytes with
                            | Error reason -> return CallOutcome.Failed(problem reason)
                            | Ok recordedEvidence ->
                                match
                                    DecisionProjection.decodeTarget
                                        contentLimits
                                        decisionLimits
                                        projection.allowedChanges
                                        projection.allowReminders
                                        projection.allowContinuation
                                        projection.offeredTools
                                        response
                                with
                                | Ok decision ->
                                    return
                                        CallOutcome.Returned
                                            { decision = decision
                                              evidence = recordedEvidence }
                                | Error reason -> return CallOutcome.Refused(problem reason)
                }

            Ok
                { adapter = client.adapter
                  decide = decide }
