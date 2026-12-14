namespace Galatea.Engine

open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea.Core

[<RequireQualifiedAccess>]
type ReviewVerdict =
    | Allow
    | AskUser of reason: string
    | Deny of reason: string

type InspectedFile =
    {
        requestedPath: string
        canonicalPath: string
        sha256: string
    }

type ReviewDecision =
    {
        verdict: ReviewVerdict
        inspected: InspectedFile list
        latencyMs: int64
    }

/// Paths retain their requested spelling, including links, until policy has checked both spellings.
[<RequireQualifiedAccess; NoEquality; NoComparison>]
type ToolAction =
    | ReadList of path: string
    | ReadText of path: string * startLine: int option * endLine: int option
    | ReadSearch of path: string * pattern: string
    | ReadOutput of id: string * startLine: int option * endLine: int option
    | ReadImage of path: string
    | Edit of EditRequest
    | ShellExec of ExecRequest
    | ShellSend of procId: string * input: string * eof: bool * waitMs: int * context: ProcessContext option
    | ShellWait of procId: string * waitMs: int * stallTimeoutMs: int option
    | ShellKill of procId: string
    | BoardPeers
    | BoardRead of afterSeq: int64
    | BoardPost of text: string * mentions: string list
    | AgentSpawn of requestedCwd: string * effective: SpawnRequest
    | AgentSend of name: string * message: string
    | AgentWait of names: string list option * mode: WaitMode * timeoutMs: int option
    | AgentKill of name: string
    | Note of content: string
    | MemoryRead of MemoryScope
    | MemoryUpdate of MemoryScope * sha256: string option * content: string
    | AskUser of prompt: string
    | WebFetch of System.Uri
    | ToolSearch of query: string
    | Mcp of McpToolInfo * arguments: JsonElement

[<NoEquality; NoComparison>]
type ReviewContext =
    {
        /// Resolved GALATEA_HOME. Host HOME and XDG_CONFIG_HOME come from the server environment.
        home: string
        workspaceRoot: string
        addDirs: (string * bool) list
        sharedDir: string
        callerIsSubAgent: bool
        readOnly: bool
        activeProcs: unit -> ProcessSummary list
        rootEntries: unit -> Entry list
        modifiedFiles: unit -> string list
        gitDirtyFiles: CancellationToken -> Task<Result<string list, string>>
        filesDir: string
        config: AppConfig
        reviewSemaphore: SemaphoreSlim
        dispatcher: ProviderDispatcher
        recordSpend: Usage -> unit
    }

module SafetyReview =
    val internal expand: home: string -> shared: string -> cwd: string -> value: string -> string
    val internal readOnlyPath: ReviewContext -> string -> bool
    val internal allowSearchPath: ReviewContext -> automatic: bool -> (string -> bool)
    val internal checkStaticHardBlock: ctx: ReviewContext -> action: ToolAction -> Result<unit, string>
    val isSafeCommand: safeCommands: string list -> command: string -> bool
    val isSensitiveForReviewerRead: home: string -> candidatePath: string -> bool

    /// Apply invariants and autonomy policy, then audit the verdict. The caller owns approval, hooks and execution.
    val decide:
        ctx: ReviewContext -> autonomy: Autonomy -> action: ToolAction -> ct: CancellationToken -> Task<ReviewDecision>

    /// Run after pre_tool_use and immediately before execution. Any error requires fresh approval.
    val verifyInspectedFiles: inspected: InspectedFile list -> Result<unit, string>
