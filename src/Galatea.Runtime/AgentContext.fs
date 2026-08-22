namespace Galatea.Runtime

open Galatea.Core

type AgentContextSettings =
    { contentLimits: ContentLimits
      maximumUtf8Bytes: int64
      maximumHistoryFacts: int
      decisionLimits: DecisionLimits
      instruction: AgentContent
      decisionFormat: AgentContent
      permissions: DecisionPermissions
      capabilityFingerprints: Map<Capability, CapabilityFingerprint> }

type AgentContextSnapshot =
    { context: ModelContext
      basis: DecisionBasis }

[<RequireQualifiedAccess>]
type AgentContextFailure =
    | MissingThread
    | Session of AgentSessionFailure
    | History of AgentHistoryFailure
    | InvalidContext of ContextBuildError
    | InvalidBasis of DecisionBasisError

module AgentContext =

    let private digest value =
        let bytes = Codec.encode value

        ContentDigest.compute bytes.LongLength bytes
        |> Result.defaultWith (fun error -> invalidOp (sprintf "bounded context digest failed: %A" error))

    let private buildFor settings views state selectStateRevisions store event =
        let threadId = AgentEvent.thread event

        match AgentSession.readThreadVersion threadId store with
        | Error failure -> Error(AgentContextFailure.Session failure)
        | Ok None -> Error AgentContextFailure.MissingThread
        | Ok(Some(threadRevision, thread)) ->
            AgentHistory.read
                settings.contentLimits
                settings.maximumHistoryFacts
                (AgentState.agent state)
                threadId
                store
            |> Result.mapError AgentContextFailure.History
            |> Result.bind (fun history ->
                Context.build
                    settings.maximumUtf8Bytes
                    settings.instruction
                    settings.decisionFormat
                    thread
                    views
                    event
                    settings.permissions
                    history.items
                    history.omitted
                |> Result.mapError AgentContextFailure.InvalidContext
                |> Result.bind (fun context ->
                    let stateRevisions = selectStateRevisions context

                    Revision.tryCreate threadRevision
                    |> Result.mapError (fun _ -> DecisionBasisError.InvalidLimit)
                    |> Result.bind (fun revision ->
                        DecisionBasis.tryCreate
                            (List.length stateRevisions)
                            settings.permissions
                            settings.decisionLimits
                            stateRevisions
                            (settings.capabilityFingerprints |> Map.toList)
                            revision
                            (digest settings.instruction)
                            (digest (settings.decisionFormat, settings.capabilityFingerprints)))
                    |> Result.mapError AgentContextFailure.InvalidBasis
                    |> Result.map (fun basis -> { context = context; basis = basis })))

    let buildWithViews settings views store state event =
        buildFor settings views state (fun _ -> []) store event

    let build settings store state event =
        buildFor
            settings
            (AgentState.views state)
            state
            (fun context -> AgentState.selectedRevisions context state)
            store
            event
