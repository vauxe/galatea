namespace Galatea.App

open System
open System.Globalization
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

type internal AgentHostResult = { agent: AgentId; thread: ThreadId }

type internal AgentHostServices =
    { dataDirectory: unit -> string
      clock: unit -> int64
      newRunIdentity: unit -> string }

module internal AgentHost =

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
        |> ContentPart.Text
        |> List.singleton
        |> AgentContent.tryCreate limits
        |> require "state content"

    let private renderReply content =
        content
        |> AgentContent.content
        |> List.map (function
            | ContentPart.Text text -> ExactText.value text
            | ContentPart.Media _
            | ContentPart.Reference _ -> abort "console replies must contain text")
        |> String.concat "\n"

    let private diagnostic limits message =
        stateContent limits message |> Problem.create

    let private outputHandler (limits: ContentLimits) (store: AgentStore) (writer: TextWriter) : CapabilityAdapter =
        { adapter = "console"
          fingerprint = CapabilityFingerprint.derive [ "console"; "reply" ]
          replayPolicy = ReplayPolicy.AtMostOnce
          createsResultEvent = false
          exclusionKey = fun _ _ -> Ok None
          reconcile = None
          execute =
            fun context call cancellation ->
                task {
                    match call with
                    | CapabilityCall.Reply content ->
                        try
                            let operation =
                                AgentStore.readOperation store (OperationId.toText context.operationId)
                                |> require "reply operation"

                            let text = renderReply content

                            let line =
                                JsonSerializer.Serialize
                                    {| sequence = operation.position
                                       text = text |}

                            do! writer.WriteLineAsync(line.AsMemory(), cancellation)
                            do! writer.FlushAsync cancellation
                            return CallOutcome.Returned None
                        with Abort message ->
                            return CallOutcome.Refused(diagnostic limits message)
                    | _ -> return CallOutcome.Refused(diagnostic limits "console handles only replies")
                } }

    let private reminderAdapters limits =
        let fingerprint =
            CapabilityFingerprint.derive [ "reminder"; "thread-scoped-key"; "one-shot-due" ]

        let schedule: CapabilityAdapter =
            { adapter = "reminder"
              fingerprint = fingerprint
              replayPolicy = ReplayPolicy.Repeatable
              createsResultEvent = true
              exclusionKey = fun _ _ -> Ok None
              reconcile = None
              execute =
                fun _ call cancellation ->
                    cancellation.ThrowIfCancellationRequested()

                    match call with
                    | CapabilityCall.ScheduleReminder(_, _, content) ->
                        Task.FromResult(CallOutcome.Returned(Some content))
                    | _ -> Task.FromResult(CallOutcome.Refused(diagnostic limits "invalid reminder call")) }

        let cancel =
            { schedule with
                createsResultEvent = false
                execute =
                    fun _ call cancellation ->
                        cancellation.ThrowIfCancellationRequested()

                        match call with
                        | CapabilityCall.CancelReminder _ -> Task.FromResult(CallOutcome.Returned None)
                        | _ -> Task.FromResult(CallOutcome.Refused(diagnostic limits "invalid reminder call")) }

        schedule, cancel

    let private contextSettings (limits: ResolvedLimits) registry replyFingerprint reminderFingerprint =
        let toolPermissions =
            registry |> ToolRegistry.permissions |> DecisionPermissions.values

        let permissions =
            DecisionPermissions.tryCreate
                (6 + toolPermissions.Length)
                ([ DecisionPermission.Change StateChangeKind.Profile
                   DecisionPermission.Change StateChangeKind.Goal
                   DecisionPermission.Change StateChangeKind.Memory
                   DecisionPermission.Call Capability.Reply
                   DecisionPermission.Call Capability.Reminder
                   DecisionPermission.Continue ]
                 @ toolPermissions)
            |> require "decision permissions"

        { contentLimits = limits.content
          maximumUtf8Bytes = limits.maximumContextUtf8Bytes
          maximumHistoryFacts = limits.maximumHistoryFacts
          decisionLimits = limits.decision
          instruction = stateContent limits.content LimitWiring.instruction
          decisionFormat = stateContent limits.content DecisionProjection.format
          permissions = permissions
          capabilityFingerprints =
            ToolRegistry.capabilityFingerprints registry
            |> Map.add Capability.Reply replyFingerprint
            |> Map.add Capability.Reminder reminderFingerprint }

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
        (services: AgentHostServices)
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
        (services: AgentHostServices)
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
        (maximumConcurrent: int)
        (maximumSteps: int)
        (settings: AgentLoopSettings)
        (store: AgentStore)
        excludedThreadIds
        cancellation
        =
        task {
            let! result =
                AgentScheduler.drain maximumConcurrent maximumSteps settings store excludedThreadIds cancellation

            result |> require "agent loop" |> ignore
        }

    let private compactRetention limits subagentHost store =
        let protectedOperations =
            subagentHost
            |> Option.map (Subagents.protectedOperationIds >> require "subagent retention")
            |> Option.defaultValue []

        AgentRetention.compact limits protectedOperations store

    let private waitForInputOrDue
        (services: AgentHostServices)
        (store: AgentStore)
        excludedThreadIds
        (notifications: ChannelReader<unit>)
        (read: Task<string option>)
        (cancellation: CancellationToken)
        =
        task {
            let now = services.clock ()

            let due =
                AgentStore.nextDueAtExcluding (excludedThreadIds ()) store
                |> require "next reminder"

            let delay =
                match due with
                | Some value when value <= now -> 0
                | Some value -> int (min (int64 Int32.MaxValue) (value - now))
                | None -> Timeout.Infinite

            use waitCancellation = CancellationTokenSource.CreateLinkedTokenSource cancellation
            let due = Task.Delay(delay, waitCancellation.Token)
            let notified = notifications.ReadAsync(waitCancellation.Token).AsTask()

            let! completed = Task.WhenAny [| read :> Task; due; notified |]
            waitCancellation.Cancel()
            cancellation.ThrowIfCancellationRequested()

            if Object.ReferenceEquals(completed, read :> Task) then
                let! line = read
                return Some line
            else
                return None
        }

    let run
        (services: AgentHostServices)
        hostWorkingDirectory
        (options: CliOptions)
        (input: Stream)
        (stdout: TextWriter)
        (stderr: TextWriter)
        cancellation
        : Task<Result<AgentHostResult, string>> =
        task {
            try
                let dataDirectory = services.dataDirectory ()
                AgentDirectory.initialize dataDirectory

                let activation =
                    AgentActivation.activate dataDirectory |> require "agent activation"

                let directory = AgentActivation.directory activation
                let host = AgentActivation.configuration activation
                let limits = AgentActivation.limits activation
                let plugins = AgentActivation.plugins activation
                let sandbox = AgentActivation.sandbox activation

                let fallbackWorkingDirectory = normalizedDirectory hostWorkingDirectory

                let requestedWorkingDirectory =
                    options.workingDirectory |> Option.map normalizedDirectory

                let store, created =
                    match AgentSession.openExisting limits.currentViews (AgentDirectory.storeDirectory directory) with
                    | Ok store -> store, false
                    | Error(AgentSessionFailure.Store { reason = AgentStoreFailure.Missing }) ->
                        let seed =
                            AgentDirectory.loadSeed (int limits.content.maxInlineUtf8Bytes) directory
                            |> require "seed"

                        let store =
                            AgentSession.create
                                (AgentDirectory.storeDirectory directory)
                                seed
                                (nonBlank
                                    16_384L
                                    (requestedWorkingDirectory |> Option.defaultValue fallbackWorkingDirectory))
                                (Instant(services.clock ()))
                                limits.content
                            |> require "initialize store"

                        store, true
                    | Error failure -> abort (sprintf "open store: %A" failure)

                use store = store

                let! recoveredModels = AgentLoop.recoverModelAttempts limits.content services.clock store cancellation

                recoveredModels |> require "model recovery" |> ignore

                let mutable state =
                    AgentSession.read limits.currentViews store |> require "agent state"

                let selectedThread =
                    match options.thread with
                    | ThreadSelection.New when created -> AgentState.defaultThread state
                    | ThreadSelection.Existing id ->
                        match AgentSession.readThread id store |> require "selected thread" with
                        | Some _ -> id
                        | None -> abort "selected thread does not exist"
                    | ThreadSelection.New ->
                        AgentSession.createThread
                            (nonBlank
                                16_384L
                                (requestedWorkingDirectory |> Option.defaultValue fallbackWorkingDirectory))
                            store
                        |> require "create thread"
                        |> ThreadContext.id

                match requestedWorkingDirectory, options.thread with
                | Some _, ThreadSelection.New -> ()
                | Some path, _ ->
                    AgentSession.setWorkingDirectory selectedThread (nonBlank 16_384L path) store
                    |> require "working directory"
                    |> ignore
                | None, _ -> ()

                state <- AgentSession.read limits.currentViews store |> require "updated agent state"

                do! stderr.WriteLineAsync("galatea: thread " + ThreadId.toText selectedThread)

                if not (List.isEmpty plugins.plugins) || not (List.isEmpty plugins.notices) then
                    let report =
                        JsonSerializer.Serialize
                            {| event = "plugin_activation"
                               plugins =
                                plugins.plugins
                                |> List.map (fun plugin ->
                                    {| selection = plugin.selection
                                       name = plugin.name
                                       manifest_digest = ContentDigest.toText plugin.manifestDigest |})
                               notices =
                                plugins.notices
                                |> List.map (fun notice ->
                                    {| selection = notice.selection
                                       subject = notice.subject
                                       reason = notice.reason |}) |}

                    do! stderr.WriteLineAsync report

                do! stderr.FlushAsync cancellation

                let mounts = ResizeArray<MountedTools>()
                let registrations = ResizeArray<ToolRegistration>()
                let mutable closeProvider = ignore
                let mutable subagentHost: SubagentHost option = None
                let mutable subagentHostClosed = false
                let notifications = Channel.CreateBounded<unit> 1

                let notify () =
                    notifications.Writer.TryWrite() |> ignore

                try
                    let skillDirectories =
                        (if host.tools.skills then
                             [ AgentDirectory.skillsDirectory directory ]
                         else
                             [])
                        @ plugins.skillDirectories

                    if not (List.isEmpty skillDirectories) then
                        let activation =
                            Skills.activate skillDirectories limits.content services.clock store
                            |> require "skills"

                        activation.registration |> Option.iter registrations.Add

                        if not (List.isEmpty activation.names) || not (List.isEmpty activation.notices) then
                            let report =
                                JsonSerializer.Serialize
                                    {| event = "skill_activation"
                                       skills = activation.names
                                       notices =
                                        activation.notices
                                        |> List.map (fun notice ->
                                            {| source = notice.source
                                               reason = notice.reason |}) |}

                            do! stderr.WriteLineAsync report
                            do! stderr.FlushAsync cancellation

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

                        if local.shell then
                            let binding =
                                sandbox
                                |> Option.defaultWith (fun () -> abort "Docker Sandbox is not activated")

                            let shellAuthority =
                                ShellAuthority.tryCreateDocker binding authority |> require "shell authority"

                            Shell.create
                                (shellWorkerLimits limits.content)
                                (localFileLimits limits.content)
                                limits.content
                                shellAuthority
                                services.clock
                                store
                            |> require "shell"
                            |> registrations.Add
                    | _ -> ()

                    for configured in host.tools.mcp do
                        let! mounted = McpTools.mount limits.content services.clock store (mountOptions configured)

                        let mounted = require "MCP mount" mounted
                        mounts.Add mounted
                        registrations.AddRange mounted.registrations

                    RecallTool.create
                        limits.content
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

                    StateTools.createStatus limits.content limits.currentViews limits.work 32 offeredTools store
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
                                limits.decision
                                limits.maximumContextUtf8Bytes
                                limits.maximumHistoryFacts
                                host.limits.maximumSubagents
                                limits.modelAttemptMilliseconds
                                limits.operationAttemptMilliseconds
                                configured.environment
                                configured.workingDirectory
                                configured.tools
                                available
                                services.clock
                                notify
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
                        ProviderWiring.activate services.clock limits (ToolRegistry.publications registry) baseProvider
                        |> require "provider activation"

                    closeProvider <- provider.close

                    subagentHost
                    |> Option.iter (fun childHost ->
                        Subagents.activate childHost provider.model |> require "subagent activation")

                    let output = outputHandler limits.content store stdout
                    let scheduleReminder, cancelReminder = reminderAdapters limits.content

                    let context =
                        contextSettings limits registry output.fingerprint scheduleReminder.fingerprint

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
                          resolveCapability =
                            function
                            | CapabilityCall.Reply _ -> Some output
                            | CapabilityCall.Tool request ->
                                ToolRegistry.resolve (ToolRequest.contract request) registry
                            | CapabilityCall.ScheduleReminder _ -> Some scheduleReminder
                            | CapabilityCall.CancelReminder _ -> Some cancelReminder }

                    let! recovered =
                        AgentLoop.recover
                            limits.content
                            services.clock
                            loopSettings.operationAttemptTimeout
                            loopSettings.resolveCapability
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

                    do!
                        drain
                            host.limits.maximumConcurrentCalls
                            host.limits.maximumCadenceSteps
                            loopSettings
                            store
                            excludedThreadIds
                            cancellation

                    let inputSource =
                        EventSource.tryCreate "console" "stdin" None |> require "input source"

                    let readLine =
                        BoundedIO.utf8LineReader host.limits.maximumInputUtf8Bytes "console input" input

                    let mutable reading = true
                    let mutable sequence = 0L
                    let mutable pending = readLine ()

                    let disconnected =
                        TaskCompletionSource<string option>(TaskCreationOptions.RunContinuationsAsynchronously).Task

                    try
                        while reading do
                            match!
                                waitForInputOrDue
                                    services
                                    store
                                    excludedThreadIds
                                    notifications.Reader
                                    pending
                                    cancellation
                            with
                            | None ->
                                do!
                                    drain
                                        host.limits.maximumConcurrentCalls
                                        host.limits.maximumCadenceSteps
                                        loopSettings
                                        store
                                        excludedThreadIds
                                        cancellation
                            | Some None ->
                                do!
                                    drain
                                        host.limits.maximumConcurrentCalls
                                        host.limits.maximumCadenceSteps
                                        loopSettings
                                        store
                                        excludedThreadIds
                                        cancellation

                                if options.mode = CliMode.Serve then
                                    pending <- disconnected
                                else
                                    reading <- false
                            | Some(Some line) ->
                                sequence <- sequence + 1L

                                if not (String.IsNullOrWhiteSpace line) then
                                    let text =
                                        ExactText.tryCreate (int64 host.limits.maximumInputUtf8Bytes) line
                                        |> require "input"

                                    state <- AgentSession.read limits.currentViews store |> require "agent state"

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
                                        [ ContentPart.Text text ]

                                    do!
                                        drain
                                            host.limits.maximumConcurrentCalls
                                            host.limits.maximumCadenceSteps
                                            loopSettings
                                            store
                                            excludedThreadIds
                                            cancellation

                                pending <- readLine ()
                    with :? OperationCanceledException when cancellation.IsCancellationRequested ->
                        ()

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
        { dataDirectory = AgentDirectory.defaultPath
          clock = fun () -> DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
          newRunIdentity = fun () -> Guid.NewGuid().ToString("N") }
