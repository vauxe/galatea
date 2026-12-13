namespace Galatea.Engine

open System.Threading
open System.Threading.Tasks
open Galatea.Core

type HookRequest =
    {
        hostEnv: Map<string, string>
        cwd: string
        call: ToolCall
        timeoutMs: int option
    }

[<RequireQualifiedAccess>]
type HookOutcome =
    | Allow of feedback: string
    | Block of reason: string
    | Warn of reason: string

module Hooks =
    val runPreToolUse: config: AppConfig -> request: HookRequest -> ct: CancellationToken -> Task<HookOutcome>

    val runPostToolUse:
        config: AppConfig -> request: HookRequest -> output: ToolOutput -> ct: CancellationToken -> Task<HookOutcome>
