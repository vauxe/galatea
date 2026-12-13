namespace Galatea.Engine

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

type ReviewAction =
    {
        toolName: string
        rawArgs: string
        /// For shell.send this is the exact input to append to the process tail.
        command: string option
        cwd: string
        targetPaths: string list
        shellSendContext: ProcessContext option
        callerIsSubAgent: bool
        activeProcs: ProcessSummary list
    }

[<NoEquality; NoComparison>]
type ReviewContext =
    {
        /// Resolved GALATEA_HOME. Host HOME and XDG_CONFIG_HOME come from the server environment.
        home: string
        workspaceRoot: string
        addDirs: (string * bool) list
        sharedDir: string
        worktreesDir: string
        rootEntries: Entry list
        modifiedFiles: string list
        gitDirtyFiles: string list
        filesDir: string
        config: AppConfig
        reviewSemaphore: SemaphoreSlim
        dispatcher: ProviderDispatcher
        recordSpend: Usage -> unit
    }

module SafetyReview =
    val internal expand: home: string -> shared: string -> cwd: string -> value: string -> string
    val internal targetsBoard: ReviewContext -> ReviewAction -> bool
    val internal fast: ReviewContext -> ReviewAction -> bool
    val checkStaticHardBlock: ctx: ReviewContext -> action: ReviewAction -> Result<unit, string>
    val isSafeCommand: safeCommands: string list -> command: string -> bool
    val isSensitiveForReviewerRead: home: string -> candidatePath: string -> bool

    /// Auto policy. The caller owns approval, hooks and execution.
    val review: ctx: ReviewContext -> action: ReviewAction -> ct: CancellationToken -> Task<ReviewDecision>

    /// Run after pre_tool_use and immediately before execution. Any error requires fresh approval.
    val verifyInspectedFiles: inspected: InspectedFile list -> Result<unit, string>
