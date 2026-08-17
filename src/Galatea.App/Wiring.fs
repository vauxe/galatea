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

module Wiring =

    open LimitWiring
    open ProviderWiring
    open Activation

    let private requiredLimits (limits: ResolvedLimits) (settings: LimitSettings) =
        let json =
            JsonSerializer.Serialize
                {| max_inline_bytes = settings.maximumInlineUtf8Bytes
                   max_referenced_bytes = settings.maximumReferencedBytes
                   max_pending_events = settings.maximumPendingEvents
                   max_threads = settings.maximumThreads
                   max_tools = settings.maximumTools
                   max_cadence_steps = settings.maximumCadenceSteps
                   max_context_units = settings.maximumContextUnits
                   response_reserve_units = settings.responseReserveUnits
                   recovery_reserve_units = settings.recoveryReserveUnits |}

        exactContent limits.content json
        |> Result.mapError (fun issue -> "host limit context is invalid: " + issue)
        |> Result.bind (fun content ->
            ProposalItemName.tryCreate "host_limits"
            |> Result.mapError (fun issue -> sprintf "host limit identity is invalid: %A" issue)
            |> Result.map (fun name ->
                RequiredContextItem.create (RequiredContextRef.Limit name) Revision.initial content))

    let private runConfiguration
        (config: AgentConfig)
        (host: HostConfig)
        (limits: ResolvedLimits)
        (peerHostBindings: PeerHostBinding list)
        =
        let source = AgentConfig.source config
        let agentDirectory = Path.GetDirectoryName source

        if String.IsNullOrWhiteSpace agentDirectory then
            Error "the selected agent configuration has no directory"
        else
            let decision =
                exactContent
                    limits.content
                    "Decide one complete atomic transition from the current event and selected state. Preserve uncertainty and leave work explicit."

            let proposalFormat = exactContent limits.content ProposalProjection.format

            let policyName =
                nonBlank 256L "ordered goal, history, and memory prefixes"
                |> Result.bind (fun name ->
                    SelectionPolicy.tryCreate name [ CandidateKind.Goal; CandidateKind.History; CandidateKind.Memory ]
                    |> Result.mapError (fun issue -> sprintf "%A" issue))

            let limitsContext = requiredLimits limits host.limits
            let policyDigest = configDigest config

            let consoleOutput =
                outputPolicy limits "console" "output:console" "process:stdout" "galatea-console-output-v1"

            match decision, proposalFormat, policyName, limitsContext, consoleOutput with
            | Ok decision, Ok proposalFormat, Ok selectionPolicy, Ok limitsContext, Ok consoleOutput ->
                Ok
                    { contentLimits = limits.content
                      threadLimits = limits.threads
                      admissionLimits = limits.admission
                      loopLimits = limits.loop
                      reminderLimits = limits.reminders
                      schedulerLimits = limits.scheduler
                      workLimits = limits.work
                      contextSelectionLimits = limits.contextSelection
                      collectionLimits = limits.collection
                      contextCapacity = limits.contextCapacity
                      decision = decision
                      proposalFormat = proposalFormat
                      outputPolicy = consoleOutput
                      outputPolicyDigest = policyDigest
                      requiredItems = [ limitsContext ]
                      selectionPolicy = selectionPolicy
                      maximumInputUtf8Bytes = host.limits.maximumInputUtf8Bytes
                      maximumCadenceSteps = host.limits.maximumCadenceSteps
                      activate = activate host limits agentDirectory policyDigest peerHostBindings }
            | Error issue, _, _, _, _
            | _, Error issue, _, _, _
            | _, _, Error issue, _, _
            | _, _, _, Error issue, _
            | _, _, _, _, Error issue -> Error issue

    let resolveConfiguration (config: AgentConfig) =
        HostConfig.parse config
        |> Result.bind (fun host ->
            resolveLimits host.limits
            |> Result.bind (fun limits ->
                peerBindings limits host.limits.maximumTools config
                |> Result.bind (runConfiguration config host limits)))

    let services () : AppServices =
        { clock = fun () -> DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() |> Instant
          newRunIdentity = fun () -> Guid.NewGuid().ToString "N"
          resolveConfiguration = resolveConfiguration }
