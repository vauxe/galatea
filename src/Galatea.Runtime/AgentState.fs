namespace Galatea.Runtime

open Galatea.Core

type AgentState =
    private
        { agentValue: AgentId
          defaultThreadValue: ThreadId
          viewsValue: CurrentViews }

module AgentState =

    let create agent defaultThread views =
        { agentValue = agent
          defaultThreadValue = defaultThread
          viewsValue = views }

    let agent state = state.agentValue
    let defaultThread state = state.defaultThreadValue
    let views state = state.viewsValue

    let withViews views (state: AgentState) = { state with viewsValue = views }

    let validate viewLimits state =
        CurrentViews.validate viewLimits state.viewsValue
        |> Result.map (fun () -> state)
