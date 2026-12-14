namespace Galatea.Core

open System.Threading
open System.Threading.Tasks

type ToolCall =
    {
        id: string
        name: string
        args: string
    }

type MediaRef =
    {
        fileId: string
        mimeType: string
        bytes: int64
    }

type ToolOutput =
    {
        content: string
        images: MediaRef list
        isError: bool
        spillId: string option
    }

type ToolResult = { callId: string; output: ToolOutput }

type ReplayScope =
    {
        provider: string
        model: string
        accountDigest: string
        prefixDigest: string option
    }

[<RequireQualifiedAccess>]
type ContentBlock =
    | Text of string
    | Opaque of scope: ReplayScope * payload: string

[<RequireQualifiedAccess>]
type TurnBlock =
    | Content of ContentBlock
    | Call of ToolCall

[<RequireQualifiedAccess>]
type TurnContent =
    | FinalText of blocks: ContentBlock list
    | ToolCalls of blocks: TurnBlock list
    | Truncated of blocks: ContentBlock list
    | Refused of reason: string

type Usage =
    {
        input: int64
        cachedInput: int64
        output: int64
    }

type InputSource =
    | User
    | Notice

[<RequireQualifiedAccess>]
type Message =
    | Prompt of InputSource * string * MediaRef list
    | Model of TurnBlock list
    | ToolResults of ToolResult list

[<RequireQualifiedAccess>]
type Outcome =
    | Finished of string
    | NeedsUser of string
    | Exhausted
    | Cancelled
    | Failed of string

[<RequireQualifiedAccess>]
type Event =
    | Input of InputSource * string * MediaRef list
    | ModelTurn of TurnContent * Usage option
    | ToolResult of ToolResult
    | Compaction of uptoSeq: int64 * summary: string * Usage option
    | Rewind of toSeq: int64

type Entry = { seq: int64; event: Event }

type Context =
    {
        systemPrefix: string
        summary: string option
        messages: Message list
    }

[<RequireQualifiedAccess>]
type ToolEvent =
    | Started of ToolCall
    | Finished of ToolResult

type Concurrency =
    | Parallel
    | Serial

type ToolSpec = { name: string; schema: string }

[<RequireQualifiedAccess>]
type ToolExecution =
    | Replied of ToolOutput
    | NeedsUser of prompt: string

[<NoEquality; NoComparison>]
type ToolDef<'a> =
    {
        spec: ToolSpec
        concurrency: Concurrency
        decode: string -> Result<'a, string>
    }

[<NoEquality; NoComparison>]
type Tool

[<RequireQualifiedAccess>]
type InferError =
    | ContextLimit of string
    | Other of string

[<RequireQualifiedAccess>]
type BudgetStatus =
    | Ok
    | SoftWarning of string
    | Exhausted

[<RequireQualifiedAccess>]
type DrainMode =
    | Continue
    | FinishIfEmpty

[<NoEquality; NoComparison>]
type Ports =
    {
        infer: Context -> ToolSpec list -> CancellationToken -> Task<Result<TurnContent * Usage option, InferError>>
        summarize: Context -> ToolSpec list -> CancellationToken -> Task<Result<string * Usage option, InferError>>
        estimate: Context -> ToolSpec list -> int64
        append: Event -> Task<Entry>
        drainInputs: DrainMode -> (InputSource * string * MediaRef list) list
        budgetStatus: unit -> BudgetStatus
        recordSpend: Usage -> unit
        emitToolEvent: ToolEvent -> unit // non-droppable lifecycle channel
    }

[<NoEquality; NoComparison>]
type LoopConfig =
    {
        systemPrefix: string
        compactAtTokens: int64
        allowParallelTools: bool
        maxSteps: int
        ports: Ports
        tools: Tool list
    }

[<AutoOpen>]
module ToolOps =
    val internal errorOutput: content: string -> ToolOutput

    val bind:
        def: ToolDef<'a> -> grant: (string -> 'a -> CancellationToken -> Task<ToolExecution>) option -> Tool option

    val toolSpec: Tool -> ToolSpec
    val toolConcurrency: Tool -> Concurrency
    val invokeTool: Tool -> callId: string -> rawArgs: string -> CancellationToken -> Task<ToolExecution>
