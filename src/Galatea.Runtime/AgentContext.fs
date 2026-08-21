namespace Galatea.Runtime

open Galatea.Core

type AgentContextSettings =
    { contentLimits: ContentLimits
      maximumUtf8Bytes: int64
      maximumHistoryFacts: int
      instruction: StateContent
      decisionFormat: StateContent
      capabilities: EffectCapabilities }

type AgentContextSnapshot =
    { context: ModelContext
      views: CurrentViews
      threadRevision: int64
      usesAgentViews: bool }

[<RequireQualifiedAccess>]
type AgentContextFailure =
    | MissingThread
    | Session of AgentSessionFailure
    | History of AgentHistoryFailure
    | InvalidContext of ContextBuildError

module AgentContext =

    let build settings store state event =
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
                let views = AgentState.views state

                Context.build
                    settings.maximumUtf8Bytes
                    settings.instruction
                    settings.decisionFormat
                    thread
                    views
                    event
                    settings.capabilities
                    history.items
                    history.omitted
                |> Result.mapError AgentContextFailure.InvalidContext
                |> Result.map (fun context ->
                    { context = context
                      views = views
                      threadRevision = threadRevision
                      usesAgentViews = true }))
