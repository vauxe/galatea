namespace Galatea.App

open System
open System.Globalization
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

type AppResult = { agent: AgentId; thread: ThreadId }

type SimpleAppServices =
    { clock: unit -> int64
      newRunIdentity: unit -> string }

module SimpleApp =

    exception private Abort of string

    let private abort message = raise (Abort message)

    let private require label =
        function
        | Ok value -> value
        | Error error -> abort (sprintf "%s: %A" label error)

    let private normalizedDirectory value =
        try
            let path = Path.GetFullPath value

            if Directory.Exists path then
                path
            else
                abort "working directory does not exist"
        with
        | :? ArgumentException
        | :? NotSupportedException
        | :? PathTooLongException -> abort "working directory is invalid"

    let private nonBlank maximum value =
        ExactText.tryCreate maximum value
        |> require "text"
        |> NonBlankText.tryCreate
        |> require "non-blank text"

    let private stateContent (limits: ContentLimits) value =
        ExactText.tryCreate limits.maxInlineUtf8Bytes value
        |> require "text content"
        |> AgentContent.Text
        |> List.singleton
        |> StateContent.tryCreate limits
        |> require "state content"

    let private renderReply content =
        content
        |> StateContent.content
        |> List.map (function
            | AgentContent.Text text -> ExactText.value text
            | AgentContent.Media _
            | AgentContent.Reference _ -> abort "console replies must contain text")
        |> String.concat "\n"

    let private diagnostic limits message = stateContent limits message

    let private outputHandler (limits: ContentLimits) (store: AgentStore) (writer: TextWriter) : EffectHandler =
        { adapter = "console"
          policy = AttemptPolicy.AtMostOnce
          recover = None
          execute =
            fun operationId effect cancellation ->
                task {
                    match effect with
                    | Effect.Reply content ->
                        try
                            let operation =
                                AgentStore.readOperation store operationId |> require "reply operation"

                            let text = renderReply content

                            let line =
                                JsonSerializer.Serialize
                                    {| sequence = operation.position
                                       text = text |}

                            do! writer.WriteLineAsync(line.AsMemory(), cancellation)
                            do! writer.FlushAsync cancellation
                            return EffectResult.Returned None
                        with Abort message ->
                            return EffectResult.Refused(diagnostic limits message)
                    | _ -> return EffectResult.Refused(diagnostic limits "console handles only replies")
                } }

    let private contextSettings (limits: ResolvedLimits) registry =
        let toolCapabilities =
            registry |> ToolRegistry.capabilities |> EffectCapabilities.values

        let capabilities =
            EffectCapabilities.tryCreate
                (4 + toolCapabilities.Length)
                ([ EffectCapability.State
                   EffectCapability.Reply
                   EffectCapability.Reminder
                   EffectCapability.Continue ]
                 @ toolCapabilities)
            |> require "capabilities"

        { contentLimits = limits.content
          maximumUtf8Bytes = limits.maximumContextUtf8Bytes
          maximumHistoryFacts = limits.maximumHistoryFacts
          instruction = stateContent limits.content LimitWiring.instruction
          decisionFormat = stateContent limits.content DecisionProjection.format
          capabilities = capabilities }

    let private mountOptions (configured: ConfiguredMcp) : McpMountOptions =
        { prefix = configured.prefix
          discoveryTimeout = TimeSpan.FromMilliseconds(float configured.discoveryTimeoutMilliseconds)
          callTimeout = TimeSpan.FromMilliseconds(float configured.callTimeoutMilliseconds)
          transport =
            match configured.transport with
            | ConfiguredMcpTransport.Stdio(maximum, command, arguments) ->
                McpMountTransport.Stdio(maximum, command, arguments)
            | ConfiguredMcpTransport.Http(maximum, url) -> McpMountTransport.Http(maximum, url) }

    let private localFileLimits (content: ContentLimits) =
        LocalFileLimits.tryCreate
            16_384L
            (min (8L * 1024L * 1024L) content.maxReferencedBytes)
            100_000
            (64L * 1024L * 1024L)
            4096
            32
            1024L
            64
            512
            (8L * 1024L * 1024L)
        |> require "local file limits"

    let private shellWorkerLimits (content: ContentLimits) =
        ShellWorkerLimits.tryCreate
            65_536L
            65_536L
            (min (64L * 1024L * 1024L) content.maxReferencedBytes)
            (int (min 65_536L content.maxReferencedBytes))
            60_000
            (24L * 60L * 60L * 1000L)
            4096L
            64
        |> require "shell worker limits"

    let private eventIdentity (state: AgentState) runIdentity source (sequence: int64) =
        EventId.derive
            [ AgentId.toText (AgentState.agent state)
              runIdentity
              EventSource.channel source
              sequence.ToString(CultureInfo.InvariantCulture) ]
        |> require "event identity"

    let private admit
        (services: SimpleAppServices)
        (limits: ResolvedLimits)
        (store: AgentStore)
        (state: AgentState)
        thread
        runIdentity
        source
        kind
        (sequence: int64)
        content
        =
        let id = eventIdentity state runIdentity source sequence

        AgentInbox.admit limits.content limits.work store id thread source kind content (services.clock ())
        |> require "event admission"
        |> ignore

    let private admitStartup
        (services: SimpleAppServices)
        (limits: ResolvedLimits)
        (store: AgentStore)
        (state: AgentState)
        thread
        runIdentity
        source
        =
        let id = eventIdentity state runIdentity source 0L

        AgentInbox.admitDerivedWithDisposition
            limits.content
            store
            id
            thread
            source
            EventKind.Startup
            []
            (services.clock ())
        |> require "startup admission"
        |> ignore

    let private drain
        (maximumSteps: int)
        (settings: AgentLoopSettings)
        (store: AgentStore)
        excludedThreadIds
        cancellation
        =
        let rec advance steps =
            task {
                if steps >= maximumSteps then
                    return ()
                else
                    match! AgentLoop.advanceExcludingThreads settings store (excludedThreadIds ()) cancellation with
                    | Error error -> return abort (sprintf "agent loop: %A" error)
                    | Ok AgentLoopStep.Idle -> return ()
                    | Ok AgentLoopStep.RetryLater -> return ()
                    | Ok AgentLoopStep.EventProcessed
                    | Ok AgentLoopStep.OperationProcessed -> return! advance (steps + 1)
            }

        advance 0

    let private compactRetention limits subagentHost store =
        let protectedOperations =
            subagentHost
            |> Option.map (Subagents.protectedOperationIds >> require "subagent retention")
            |> Option.defaultValue []

        AgentRetention.compact limits protectedOperations store

    let private waitForInputOrDue
        (services: SimpleAppServices)
        (store: AgentStore)
        excludedThreadIds
        (read: Task<string option>)
        cancellation
        =
        task {
            let now = services.clock ()

            let due =
                AgentStore.nextDueAtExcluding (excludedThreadIds ()) store
                |> require "next reminder"

            let delay =
                match due with
                | Some value when value <= now -> 0
                | Some value -> int (min 1000L (value - now))
                | None -> 1000

            let wake = Task.Delay(delay, cancellation)
            let! completed = Task.WhenAny(read :> Task, wake)

            if Object.ReferenceEquals(completed, read :> Task) then
                let! line = read
                return Some line
            else
                return None
        }

    let run
        (services: SimpleAppServices)
        hostWorkingDirectory
        (options: CliOptions)
        (input: Stream)
        (stdout: TextWriter)
        (stderr: TextWriter)
        cancellation
        : Task<Result<AppResult, string>> =
        task {
            try
                let directory =
                    AgentDirectory.select options.agentDirectory |> require "agent directory"

                let config = AgentDirectory.loadConfig directory |> require "configuration"
                let host = HostConfig.parse config |> require "configuration"
                let limits = LimitWiring.resolveLimits host.limits |> require "limits"
                let maximumThreads = host.limits.maximumThreads
                let fallbackWorkingDirectory = normalizedDirectory hostWorkingDirectory

                let requestedWorkingDirectory =
                    options.workingDirectory |> Option.map normalizedDirectory

                let store =
                    match options.mode with
                    | CliMode.Create ->
                        let seed =
                            AgentDirectory.loadSeed (int limits.content.maxInlineUtf8Bytes) directory
                            |> require "seed"

                        AgentSession.create
                            maximumThreads
                            (AgentDirectory.storeDirectory directory)
                            seed
                            (nonBlank
                                16_384L
                                (requestedWorkingDirectory |> Option.defaultValue fallbackWorkingDirectory))
                            (Instant(services.clock ()))
                            limits.content
                        |> require "create agent"
                    | CliMode.Open ->
                        AgentSession.openExisting
                            maximumThreads
                            limits.currentViews
                            (AgentDirectory.storeDirectory directory)
                        |> require "open agent"

                use store = store

                let! recoveredModels = AgentLoop.recoverModelAttempts limits.content services.clock store cancellation

                recoveredModels |> require "model recovery" |> ignore

                let mutable state =
                    AgentSession.read maximumThreads limits.currentViews store
                    |> require "agent state"

                let selectedThread =
                    match options.thread with
                    | ThreadSelection.Default -> AgentState.defaultThread state
                    | ThreadSelection.Existing id ->
                        match AgentSession.readThread id store |> require "selected thread" with
                        | Some _ -> id
                        | None -> abort "selected thread does not exist"
                    | ThreadSelection.New ->
                        AgentSession.createThread
                            maximumThreads
                            (nonBlank
                                16_384L
                                (requestedWorkingDirectory |> Option.defaultValue fallbackWorkingDirectory))
                            store
                        |> require "create thread"
                        |> ThreadContext.id

                match requestedWorkingDirectory, options.thread with
                | Some path, ThreadSelection.New -> ()
                | Some path, _ ->
                    AgentSession.setWorkingDirectory selectedThread (nonBlank 16_384L path) store
                    |> require "working directory"
                    |> ignore
                | None, _ -> ()

                state <-
                    AgentSession.read maximumThreads limits.currentViews store
                    |> require "updated agent state"

                do! stderr.WriteLineAsync("galatea: thread " + ThreadId.toText selectedThread)
                do! stderr.FlushAsync cancellation

                let mounts = ResizeArray<MountedTools>()
                let registrations = ResizeArray<ToolRegistration>()
                let mutable closeProvider = ignore
                let mutable subagentHost: SubagentHost option = None
                let mutable subagentHostClosed = false

                try
                    if host.tools.skills then
                        Skills.create (AgentDirectory.skillsDirectory directory) limits.content services.clock store
                        |> require "skills"
                        |> Option.iter registrations.Add

                    match host.tools.local with
                    | Some local ->
                        let authority =
                            LocalAuthority.tryCreate
                                local.root
                                (AgentDirectory.storeDirectory directory :: local.excluded)
                            |> require "local authority"

                        if local.files then
                            LocalTools.create
                                (localFileLimits limits.content)
                                limits.content
                                authority
                                services.clock
                                store
                            |> require "local tools"
                            |> registrations.AddRange

                        match local.shell with
                        | Some configured ->
                            let shellAuthority =
                                ShellAuthority.tryCreate configured.program configured.arguments authority
                                |> require "shell authority"

                            Shell.create
                                (shellWorkerLimits limits.content)
                                (localFileLimits limits.content)
                                limits.content
                                shellAuthority
                                services.clock
                                store
                            |> require "shell"
                            |> registrations.Add
                        | None -> ()
                    | _ -> ()

                    for configured in host.tools.mcp do
                        let! mounted = McpTools.mount limits.content services.clock store (mountOptions configured)

                        let mounted = require "MCP mount" mounted
                        mounts.Add mounted
                        registrations.AddRange mounted.registrations

                    if not (List.isEmpty host.peers) then
                        PeerMessaging.create limits.content services.clock (AgentState.agent state) host.peers
                        |> require "peer messaging"
                        |> registrations.Add

                    RecallTool.create
                        limits.content
                        maximumThreads
                        limits.currentViews
                        { maximumPageSize = 32
                          maximumScannedItems = 4096 }
                        store
                    |> require "recall tool"
                    |> registrations.Add

                    let offeredTools =
                        let names = registrations |> Seq.map _.name |> List.ofSeq

                        match host.tools.subagents with
                        | Some _ -> "status" :: "subagent" :: names
                        | None -> "status" :: names

                    StateTools.createStatus
                        limits.content
                        maximumThreads
                        limits.currentViews
                        limits.work
                        32
                        offeredTools
                        store
                    |> require "status tool"
                    |> registrations.Add

                    match host.tools.subagents with
                    | Some configured ->
                        let available =
                            ToolRegistry.tryCreate
                                host.limits.maximumTools
                                limits.maximumToolDescriptionBytes
                                limits.maximumToolSchemaBytes
                                (List.ofSeq registrations)
                            |> require "subagent child tools"

                        let childHost, registration =
                            Subagents.create
                                limits.content
                                limits.currentViews
                                limits.work
                                maximumThreads
                                limits.maximumContextUtf8Bytes
                                limits.maximumHistoryFacts
                                host.limits.maximumSubagents
                                (int64 limits.modelAttemptMilliseconds)
                                configured.environment
                                configured.workingDirectory
                                configured.tools
                                available
                                services.clock
                                store
                            |> require "subagents"

                        subagentHost <- Some childHost
                        registrations.Add registration
                    | None -> ()

                    let registry =
                        ToolRegistry.tryCreate
                            host.limits.maximumTools
                            limits.maximumToolDescriptionBytes
                            limits.maximumToolSchemaBytes
                            (List.ofSeq registrations)
                        |> require "tool registry"

                    let baseProvider =
                        ProviderWiring.create limits host.model store |> require "provider"

                    let provider =
                        ProviderWiring.activate limits (ToolRegistry.publications registry) baseProvider
                        |> require "provider activation"

                    closeProvider <- provider.close

                    subagentHost
                    |> Option.iter (fun childHost ->
                        Subagents.activate childHost provider.model |> require "subagent activation")

                    let context = contextSettings limits registry
                    let output = outputHandler limits.content store stdout

                    let loopSettings: AgentLoopSettings =
                        { contentLimits = limits.content
                          viewLimits = limits.currentViews
                          workLimits = limits.work
                          decisionBlocker = None
                          modelAttemptTimeout = TimeSpan.FromMilliseconds(float limits.modelAttemptMilliseconds)
                          operationAttemptTimeout = TimeSpan.FromMilliseconds(float limits.operationAttemptMilliseconds)
                          clock = services.clock
                          buildContext =
                            fun current event ->
                                AgentContext.build context store current event |> Result.mapError (sprintf "%A")
                          model = provider.model
                          resolveEffect =
                            function
                            | Effect.Reply _ -> Some output
                            | Effect.CallTool request -> ToolRegistry.resolve (ToolRequest.contract request) registry
                            | _ -> None }

                    let! recovered =
                        AgentLoop.recover
                            limits.content
                            services.clock
                            loopSettings.operationAttemptTimeout
                            loopSettings.resolveEffect
                            store
                            cancellation

                    recovered |> require "recovery" |> ignore

                    compactRetention limits.retention subagentHost store
                    |> require "retention"
                    |> ignore

                    subagentHost
                    |> Option.iter (fun childHost -> Subagents.resume childHost |> require "subagent recovery")

                    let runIdentity = services.newRunIdentity ()

                    if String.IsNullOrWhiteSpace runIdentity then
                        abort "run identity is invalid"

                    let startupSource =
                        EventSource.tryCreate "console" "startup" None |> require "startup source"

                    admitStartup services limits store state selectedThread runIdentity startupSource

                    let excludedThreadIds () =
                        subagentHost |> Option.map Subagents.childThreadIds |> Option.defaultValue []

                    do! drain host.limits.maximumCadenceSteps loopSettings store excludedThreadIds cancellation

                    let inputSource =
                        EventSource.tryCreate "console" "stdin" None |> require "input source"

                    let readLine =
                        BoundedIO.utf8LineReader host.limits.maximumInputUtf8Bytes "console input" input

                    let mutable reading = true
                    let mutable sequence = 0L
                    let mutable pending = readLine ()

                    while reading do
                        match! waitForInputOrDue services store excludedThreadIds pending cancellation with
                        | None ->
                            do! drain host.limits.maximumCadenceSteps loopSettings store excludedThreadIds cancellation
                        | Some None ->
                            do! drain host.limits.maximumCadenceSteps loopSettings store excludedThreadIds cancellation
                            reading <- false
                        | Some(Some line) ->
                            sequence <- sequence + 1L

                            if not (String.IsNullOrWhiteSpace line) then
                                let text =
                                    ExactText.tryCreate (int64 host.limits.maximumInputUtf8Bytes) line
                                    |> require "input"

                                state <-
                                    AgentSession.read maximumThreads limits.currentViews store
                                    |> require "agent state"

                                admit
                                    services
                                    limits
                                    store
                                    state
                                    selectedThread
                                    runIdentity
                                    inputSource
                                    EventKind.Input
                                    sequence
                                    [ AgentContent.Text text ]

                                do!
                                    drain
                                        host.limits.maximumCadenceSteps
                                        loopSettings
                                        store
                                        excludedThreadIds
                                        cancellation

                            pending <- readLine ()

                    subagentHost |> Option.iter Subagents.close
                    subagentHostClosed <- true

                    compactRetention limits.retention subagentHost store
                    |> require "retention"
                    |> ignore

                    return
                        Ok
                            { agent = AgentState.agent state
                              thread = selectedThread }
                finally
                    if not subagentHostClosed then
                        subagentHost |> Option.iter Subagents.close

                    closeProvider ()

                    for mounted in Seq.rev mounts do
                        mounted.close ()
            with
            | Abort message -> return Error message
            | :? IOException as failure -> return Error failure.Message
            | :? UnauthorizedAccessException as failure -> return Error failure.Message
            | :? InvalidDataException as failure -> return Error failure.Message
        }

    let services () =
        { clock = fun () -> DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
          newRunIdentity = fun () -> Guid.NewGuid().ToString("N") }
