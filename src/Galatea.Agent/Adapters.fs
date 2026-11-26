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
        turn: MessageId
        settings: Settings
        /// The Session working directory; relative paths resolve against it.
        directory: string
        /// The Session's storage directory, where task outputs and saved files live.
        sessionDirectory: string
        /// The resolved path from the permission decision, when the host admitted a path target.
        reviewedPath: string option
        /// Publishes adapter state while the Session and issuing turn are active.
        commitObservation: (unit -> unit) -> unit
        /// Requests a pause after this turn if every tool call returns successfully.
        yieldTurn: unit -> unit
        /// Appends to the task's output file, which clients and the model can read while it runs.
        write: string -> unit
        /// Saves bytes under the Session directory and returns their reference, for images and attachments.
        save: string -> byte array -> FileRef
    }

    member context.CommitIfActive(commit: unit -> unit) =
        let mutable committed = false

        context.commitObservation (fun () ->
            commit ()
            committed <- true)

        if committed then
            Ok()
        else
            Error "The calling turn is no longer active."

type ToolAdapter =
    {
        spec: ToolSpec
        source: string
        kind: ToolKind
        /// How long the final tool batch waits for the result before the call continues in the background.
        inlineWait: string -> TimeSpan
        /// What the call acts on, for permission decisions.
        target: ToolScope -> string -> Result<Target, string>
        run: ToolContext -> string -> CancellationToken -> Task<Outcome>
    }

module ToolAdapter =
    let private mcpMarker = "MCP ("

    let mcpSource prefix = mcpMarker + prefix + ")"

    let internal mcpPrefix (adapter: ToolAdapter) =
        let source = adapter.source

        if source.StartsWith(mcpMarker, StringComparison.Ordinal) && source.EndsWith(')') then
            Some(source.Substring(mcpMarker.Length, source.Length - mcpMarker.Length - 1))
        else
            None

[<RequireQualifiedAccess>]
type Verdict =
    | Allow
    | Block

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
    | Delta of SessionId * after: MessageId option * reasoning: bool * text: string
    | TaskChanged of TaskRecord
    | PermissionRequested of TaskRecord
    | Retry of SessionId * attempt: int * delay: TimeSpan * reason: string
    | SessionChanged of SessionId

type ToolSnapshot =
    { tools: ToolAdapter list
      planTools: ToolAdapter list
      childTools: ToolAdapter list
      writableChildTools: ToolAdapter list }

type HostConfig =
    {
        model: Settings -> ModelAdapter
        loadedSkill: ToolCall -> string option
        tools: ToolAdapter list
        planTools: ToolAdapter list
        childTools: ToolAdapter list
        writableChildTools: ToolAdapter list
        toolSnapshot: (unit -> ToolSnapshot) option
        childDirectory: string -> string -> Result<string, string>
        instructions: Session -> Set<string> -> string
        stop: Session -> string -> CancellationToken -> Task<Result<unit, string>>
        permissionScope: Scope -> Result<Scope, string>
        rules: unit -> Rules
        classifier: Classifier option
        contextWindow: Settings -> int64
        reservedOutput: Settings -> int64
        /// Concurrent leaf tool tasks in this host; further leaf tasks wait as Pending.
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
        publish: Event -> unit
        onSessionCleared: SessionId -> unit
    }

module HostConfig =
    let defaults model tools =
        { model = model
          loadedSkill = fun _ -> None
          tools = tools
          planTools = tools |> List.filter (fun tool -> tool.kind = ToolKind.Read)
          childTools = tools |> List.filter (fun tool -> tool.kind = ToolKind.Read)
          writableChildTools = []
          toolSnapshot = None
          childDirectory = fun _ _ -> Error "Writable child Sessions are unavailable."
          instructions = fun _ _ -> ""
          stop = fun _ _ _ -> Task.FromResult(Ok())
          permissionScope = Ok
          rules = fun () -> Permissions.empty
          classifier = None
          contextWindow = fun _ -> 200_000L
          reservedOutput = fun _ -> 32_000L
          maxTasks = 16
          maxDepth = 3
          inlineChars = 30_000
          retryDelays = [ 1.; 2.; 4.; 8.; 16. ] |> List.map TimeSpan.FromSeconds
          classifierTimeout = TimeSpan.FromSeconds 30.
          clock = fun () -> DateTimeOffset.UtcNow
          home = Environment.GetFolderPath Environment.SpecialFolder.UserProfile
          publish = ignore
          onSessionCleared = ignore }
