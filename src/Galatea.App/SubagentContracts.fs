namespace Galatea.App

open System
open System.Globalization
open System.Text.Json
open System.Text.Json.Serialization
open System.Threading
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

[<RequireQualifiedAccess>]
type SubagentsFailure =
    | ResultCapacityTooSmall
    | InvalidConfiguration of string

type SubagentModelContext =
    private
        { subagentValue: SubagentId
          threadValue: ThreadContext
          initialValue: StateContent
          environmentValue: NonBlankText
          decisionValue: StateContent
          proposalFormatValue: StateContent
          turnValue: int
          maximumTurnsValue: int
          maximumActionsPerTurnValue: int
          maximumDurationMillisecondsValue: int64
          historyValue: HistoryCandidate list
          eventValue: AgentEvent
          toolsValue: ToolPublication list }

module SubagentModelContext =
    let subagent value = value.subagentValue
    let thread value = value.threadValue
    let initial value = value.initialValue
    let environment value = value.environmentValue
    let decision value = value.decisionValue
    let proposalFormat value = value.proposalFormatValue
    let turn value = value.turnValue
    let maximumTurns value = value.maximumTurnsValue
    let maximumActionsPerTurn value = value.maximumActionsPerTurnValue
    let maximumDurationMilliseconds value = value.maximumDurationMillisecondsValue
    let history value = value.historyValue
    let event value = value.eventValue
    let tools value = value.toolsValue

[<RequireQualifiedAccess>]
type SubagentModelDecision =
    | Continue of ToolRequest list
    | Complete of StateContent
    | Fail of StateContent
    | Lost of StateContent

type SubagentModelOutcome =
    private
        { decisionValue: SubagentModelDecision
          usageValue: ResourceUsage option }

module SubagentModelOutcome =
    let create decision usage =
        { decisionValue = decision
          usageValue = usage }

    let decision outcome = outcome.decisionValue
    let usage outcome = outcome.usageValue

type SubagentModel = SubagentModelContext -> CancellationToken -> Task<SubagentModelOutcome>

type SubagentRunnerConfiguration =
    { agent: Agent
      limits: SubagentLimits
      stateLimits: StateLimits
      loopLimits: LoopLimits
      workLimits: WorkLimits
      contextCapacity: ContextCapacity
      decision: StateContent
      proposalFormat: StateContent
      tools: ToolRegistry
      model: SubagentModel
      clock: unit -> Instant }

[<RequireQualifiedAccess>]
type SubagentAdvanceResult =
    | Progressed of ValidatedTransition
    | Waiting
    | TerminalDelivered of Subagent
    | TerminalDeliveryPending of Subagent

[<RequireQualifiedAccess>]
type SubagentAdvanceFailure =
    | Record of SubagentError
    | Context of string
    | Loop of LoopResult
    | Operation of OperationError

type SubagentAdvanceError =
    { subagentId: SubagentId
      reason: SubagentAdvanceFailure }
