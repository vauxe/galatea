namespace Galatea.Agent

open System
open System.Threading
open System.Threading.Tasks

[<RequireQualifiedAccess>]
type ProviderErrorKind =
    | RateLimit
    | Unavailable
    | ContextLimit
    | Authentication
    | InvalidRequest
    | Other

type ProviderError =
    {
        kind: ProviderErrorKind
        message: string
        /// Whether generation may have started; only requests that did not start are retried.
        started: bool
        retryAfter: TimeSpan option
    }

type ModelAdapter =
    {
        /// Streams one model request. The callback receives (isReasoning, text) deltas.
        stream:
            ModelRequest -> (bool -> string -> unit) -> CancellationToken -> Task<Result<AssistantTurn, ProviderError>>
    }

/// Where a call's relative paths resolve, for its permission target.
type ToolScope =
    {
        /// The Session working directory.
        directory: string
        /// The Session's storage directory, where task outputs and saved files live.
        sessionDirectory: string
    }

type ToolContext =
    {
        session: SessionId
        /// The Session working directory; relative paths resolve against it.
        directory: string
        /// The Session's storage directory, where task outputs and saved files live.
        sessionDirectory: string
        /// Appends to the task's output file, which clients and the model can read while it runs.
        write: string -> unit
        /// Saves bytes under the Session directory and returns their reference, for images and attachments.
        save: string -> byte array -> FileRef
    }

type ToolAdapter =
    {
        spec: ToolSpec
        source: string
        kind: ToolKind
        /// How long a step waits for the result before the call continues in the background.
        inlineWait: TimeSpan
        /// What the call acts on, for permission decisions.
        target: ToolScope -> string -> Result<Target, string>
        run: ToolContext -> string -> CancellationToken -> Task<Outcome>
    }

[<RequireQualifiedAccess>]
type Verdict =
    | Allow
    | Block of string

type ClassifyRequest =
    { settings: Settings
      userMessages: string list
      call: ToolCall
      subject: Subject }

/// `Auto` mode: decides calls no rule decides. An error or block opens a permission prompt.
type Classifier = ClassifyRequest -> CancellationToken -> Task<Result<Verdict * Usage, string>>

[<RequireQualifiedAccess>]
type Event =
    | MessageAppended of StoredMessage
    | Delta of SessionId * reasoning: bool * text: string
    | TaskChanged of TaskRecord
    | PermissionRequested of TaskRecord
    | Retry of SessionId * attempt: int * delay: TimeSpan * reason: string
    | SessionChanged of SessionId

type HostConfig =
    {
        model: Settings -> ModelAdapter
        tools: ToolAdapter list
        instructions: Session -> string
        rules: unit -> Rules
        classifier: Classifier option
        contextWindow: Settings -> int64
        reservedOutput: int64
        /// Concurrent running tasks in this host; further tasks wait as Pending.
        maxTasks: int
        /// Child agent depth below a root Session.
        maxDepth: int
        /// Inline result size; larger text is saved with a preview.
        inlineChars: int
        retryDelays: TimeSpan list
        classifierTimeout: TimeSpan
        clock: unit -> DateTimeOffset
        /// The user's home directory, for `~/` permission patterns.
        home: string
        /// The name recorded beside each root this host claims, so other hosts can name the owner.
        holder: string option
        publish: Event -> unit
    }

module HostConfig =
    let defaults model tools =
        { model = model
          tools = tools
          instructions = fun _ -> ""
          rules = fun () -> Permissions.empty
          classifier = None
          contextWindow = fun _ -> 200_000L
          reservedOutput = 32_000L
          maxTasks = 16
          maxDepth = 3
          inlineChars = 30_000
          retryDelays = [ 1.; 2.; 4.; 8.; 16. ] |> List.map TimeSpan.FromSeconds
          classifierTimeout = TimeSpan.FromSeconds 30.
          clock = fun () -> DateTimeOffset.UtcNow
          home = Environment.GetFolderPath Environment.SpecialFolder.UserProfile
          holder = None
          publish = ignore }
