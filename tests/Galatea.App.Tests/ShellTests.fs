module Galatea.App.ShellTests

open System
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.App
open Galatea.Core
open Galatea.Runtime

let private requireOk label =
    function
    | Ok value -> value
    | Error error -> failtestf "%s failed: %A" label error

let private workerLimits =
    ShellWorkerLimits.tryCreate 4096L 4096L 64L 64 3000 8
    |> requireOk "shell worker limits"

let private localLimits =
    LocalFileLimits.tryCreate 4096L 4096L 256 65_536L 512 16 512L 8 32 65_536L
    |> requireOk "local limits"

let private oneActiveSession =
    ShellWorkerLimits.tryCreate 4096L 4096L 4096L 4096 3000 1
    |> requireOk "one active shell session"

let private singleSessionLimit =
    ShellWorkerLimits.tryCreate 4096L 4096L 4096L 4096 3000 1
    |> requireOk "shell session"

let private shellMetadata (content: AgentContent) =
    match AgentContent.content content with
    | ContentPart.Text metadata :: _ ->
        use document = JsonDocument.Parse(ExactText.value metadata)
        document.RootElement.Clone()
    | value -> failtestf "shell result has no metadata: %A" value

let private shellBody (content: AgentContent) =
    match AgentContent.content content with
    | [ ContentPart.Text _; ContentPart.Text body ] -> ExactText.value body
    | value -> failtestf "shell result has no inline output: %A" value

let private returnedResults limits state store =
    AgentHistory.read limits 64 (AgentState.agent state) (AgentState.defaultThread state) store
    |> requireOk "history"
    |> _.items
    |> List.choose (fun item ->
        match HistoryCandidate.kind item, HistoryCandidate.detail item, HistoryCandidate.source item with
        | HistoryCandidateKind.Result, HistoryDetail.Available content, HistorySource.Operation operationId when
            AgentStore.readOperation store (OperationId.toText operationId)
            |> requireOk "result operation"
            |> _.kind
            <> OperationKind.Model
            ->
            Some content
        | _ -> None)

let ``shell keeps one durable session across adapter reconstruction`` () =
    if not (OperatingSystem.IsLinux()) then
        skiptest "the durable shell adapter requires Linux process ownership"

    let root =
        Path.Combine(Path.GetTempPath(), "galatea-shell-test-" + Guid.NewGuid().ToString("N"))

    let work = Path.Combine(root, "work")
    let storeDirectory = Path.Combine(root, "store")
    Directory.CreateDirectory work |> ignore
    let resolved = LimitWiring.resolveLimits HostConfig.defaults |> requireOk "limits"

    let exact maximum value =
        ExactText.tryCreate maximum value |> requireOk "exact text"

    let content value =
        AgentContent.tryCreate resolved.content [ ContentPart.Text(exact resolved.content.maxInlineUtf8Bytes value) ]
        |> requireOk "content"

    let working =
        exact 16_384L work |> NonBlankText.tryCreate |> requireOk "working directory"

    let mutable cleanupSession = None

    try
        use store =
            AgentSession.create
                storeDirectory
                (exact resolved.content.maxInlineUtf8Bytes "profile")
                working
                (Instant 1L)
                resolved.content
            |> requireOk "store"

        let localAuthority =
            LocalAuthority.tryCreate root [ storeDirectory ] |> requireOk "local authority"

        let shellAuthority =
            ShellAuthority.createHostForTests "/bin/sh" [ "-c" ] localAuthority

        let createRegistration () =
            Shell.create workerLimits localLimits resolved.content shellAuthority (fun () -> 20L) store
            |> requireOk "shell registration"

        let mutable registration = createRegistration ()

        let contract =
            ToolRegistry.tryCreate 1 4096L 16_384L [ registration ]
            |> requireOk "registry"
            |> ToolRegistry.publications
            |> List.exactlyOne
            |> ToolPublication.contract

        let exclusionOperation =
            OperationId.derive [ "shell-exclusion" ] |> requireOk "exclusion operation"

        let exclusion input =
            registration.handler.exclusionKey
                exclusionOperation
                (CapabilityCall.Tool(ToolRequest.create contract (content input)))
            |> requireOk "shell exclusion"
            |> Option.map ExclusionKey.value

        let session = ShellWorker.deriveSession exclusionOperation

        Expect.equal
            (exclusion "{\"operation\":\"run\",\"command\":\"printf ok\"}")
            (exclusion ("{\"operation\":\"interact\",\"session\":\"" + session + "\"}"))
            "all controls for one durable session share one exclusion key"

        let state = AgentSession.read resolved.currentViews store |> requireOk "state"

        let thread = AgentState.defaultThread state
        let mutable now = 10L

        let clock () =
            now <- now + 1L
            now

        let capabilities =
            DecisionPermissions.tryCreate 1 [ DecisionPermission.Call(Capability.Tool contract) ]
            |> requireOk "capabilities"

        let contextSettings: AgentContextSettings =
            { contentLimits = resolved.content
              maximumUtf8Bytes = resolved.maximumContextUtf8Bytes
              maximumHistoryFacts = resolved.maximumHistoryFacts
              decisionLimits = resolved.decision
              instruction = content "decide"
              decisionFormat = content "decision"
              permissions = capabilities
              capabilityFingerprints = Map.ofList [ Capability.Tool contract, registration.handler.fingerprint ] }

        let mutable nextToolInput: string option = None

        let model: ModelAdapter =
            { adapter = "test-model"
              decide =
                fun _ _ _ ->
                    let calls =
                        match nextToolInput with
                        | Some input ->
                            nextToolInput <- None
                            [ CapabilityCall.Tool(ToolRequest.create contract (content input)) ]
                        | None -> []

                    Decision.tryCreate resolved.decision [] calls None
                    |> requireOk "decision"
                    |> fun decision ->
                        CallOutcome.Returned
                            { decision = decision
                              evidence = content "test evidence" }
                    |> System.Threading.Tasks.Task.FromResult }

        let settings () : AgentLoopSettings =
            { contentLimits = resolved.content
              viewLimits = resolved.currentViews
              workLimits = resolved.work
              decisionBlocker = None
              modelAttemptTimeout = TimeSpan.FromMinutes 1.0
              operationAttemptTimeout = TimeSpan.FromMinutes 1.0
              clock = clock
              buildContext =
                fun current event -> AgentContext.build contextSettings store current event |> Result.mapError string
              model = model
              resolveCapability =
                function
                | CapabilityCall.Tool request when ToolRequest.contract request = contract -> Some registration.handler
                | _ -> None }

        let mutable eventSequence = 0L

        let invoke input =
            eventSequence <- eventSequence + 1L
            nextToolInput <- Some input

            let eventId =
                EventId.derive [ "shell-test"; eventSequence.ToString() ]
                |> requireOk "event id"

            let source = EventSource.tryCreate "test" "input" None |> requireOk "source"

            AgentInbox.admit
                resolved.content
                resolved.work
                store
                eventId
                thread
                source
                EventKind.Input
                (content "invoke shell" |> AgentContent.content)
                (clock ())
            |> requireOk "admit"
            |> ignore

            for label in [ "model"; "shell"; "result" ] do
                AgentLoop.advance (settings ()) store CancellationToken.None
                |> _.GetAwaiter().GetResult()
                |> requireOk label
                |> ignore

            returnedResults resolved.content state store |> List.last

        let started =
            invoke
                "{\"operation\":\"run\",\"command\":\"printf 'AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA'; IFS= read -r line; printf 'got:%s' \\\"$line\\\"; sleep 30\",\"wait_ms\":100}"

        let startedMetadata = shellMetadata started

        let session =
            startedMetadata.GetProperty("session").GetString()
            |> Option.ofObj
            |> Option.defaultWith (fun () -> failtest "shell session was null")

        cleanupSession <- Some session
        Expect.equal (startedMetadata.GetProperty("command_state").GetString()) "running" "the command is live"

        registration <- createRegistration ()

        let firstOutput =
            match AgentContent.content started with
            | [ ContentPart.Text _; ContentPart.Text body ] -> ExactText.value body
            | [ ContentPart.Text _ ] ->
                invoke (
                    "{\"operation\":\"interact\",\"session\":"
                    + JsonSerializer.Serialize session
                    + ",\"wait_ms\":3000}"
                )
                |> shellBody
            | value -> failtestf "shell result has invalid content: %A" value

        Expect.equal firstOutput (String.replicate 64 "A") "one observation stays within the active buffer"

        let interacted =
            invoke (
                "{\"operation\":\"interact\",\"session\":"
                + JsonSerializer.Serialize session
                + ",\"input\":\"hello\\n\",\"wait_ms\":1000}"
            )

        Expect.equal
            (shellBody interacted)
            (String.replicate 16 "A" + "got:hello")
            "consumed output releases buffer capacity without losing later bytes"

        let interactedMetadata = shellMetadata interacted
        Expect.equal (interactedMetadata.GetProperty("session").GetString()) session "the handle is stable"

        let terminated =
            invoke (
                "{\"operation\":\"terminate\",\"session\":"
                + JsonSerializer.Serialize session
                + ",\"wait_ms\":3000}"
            )

        let terminatedMetadata = shellMetadata terminated

        Expect.equal
            (terminatedMetadata.GetProperty("command_state").GetString())
            "terminated"
            "termination is observed"

        Expect.isTrue
            (terminatedMetadata.GetProperty("ownership_complete").GetBoolean())
            "the complete owned process set stopped"

        cleanupSession <- None
    finally
        cleanupSession
        |> Option.iter (fun session ->
            try
                let operation =
                    OperationId.derive [ "shell-test-cleanup" ] |> requireOk "cleanup id"

                use store =
                    AgentSession.openExisting resolved.currentViews storeDirectory
                    |> requireOk "cleanup store"

                let backend =
                    ShellWorker.Backend(
                        Path.Combine(storeDirectory, "shell-sessions"),
                        "/bin/sh",
                        [ "-c" ],
                        workerLimits,
                        store
                    )

                backend.TerminateAsync(operation, session, 3000, CancellationToken.None)
                |> _.GetAwaiter().GetResult()
                |> ignore
            with _ ->
                ())

        if Directory.Exists root then
            Directory.Delete(root, true)

let ``completed shell sessions do not consume active capacity`` () =
    if not (OperatingSystem.IsLinux()) then
        skiptest "the durable shell adapter requires Linux process ownership"

    let root =
        Path.Combine(Path.GetTempPath(), "galatea-shell-capacity-test-" + Guid.NewGuid().ToString("N"))

    let work = Path.Combine(root, "work")
    let storeDirectory = Path.Combine(root, "store")
    Directory.CreateDirectory work |> ignore
    let resolved = LimitWiring.resolveLimits HostConfig.defaults |> requireOk "limits"

    let exact maximum value =
        ExactText.tryCreate maximum value |> requireOk "exact text"

    let working =
        exact 16_384L work |> NonBlankText.tryCreate |> requireOk "working directory"

    try
        use store =
            AgentSession.create
                storeDirectory
                (exact resolved.content.maxInlineUtf8Bytes "profile")
                working
                (Instant 1L)
                resolved.content
            |> requireOk "store"

        let backend =
            ShellWorker.Backend(
                Path.Combine(storeDirectory, "shell-sessions"),
                "/bin/sh",
                [ "-c" ],
                oneActiveSession,
                store
            )

        let run name =
            let operation = OperationId.derive [ name ] |> requireOk "operation"

            backend.StartAsync(operation, work, "printf done", 3000, CancellationToken.None)
            |> _.GetAwaiter().GetResult()
            |> requireOk name

        let first = run "first"
        let second = run "second"

        Expect.isTrue (ShellSnapshot.ownershipComplete first) "the first process released its physical resource"
        Expect.isTrue (ShellSnapshot.ownershipComplete second) "a later process can acquire the released slot"
    finally
        if Directory.Exists root then
            Directory.Delete(root, true)

let ``concurrent shell starts share one active capacity gate`` () =
    if not (OperatingSystem.IsLinux()) then
        skiptest "the durable shell adapter requires Linux process ownership"

    let root =
        Path.Combine(Path.GetTempPath(), "galatea-shell-concurrency-test-" + Guid.NewGuid().ToString("N"))

    let work = Path.Combine(root, "work")
    let storeDirectory = Path.Combine(root, "store")
    Directory.CreateDirectory work |> ignore
    let resolved = LimitWiring.resolveLimits HostConfig.defaults |> requireOk "limits"

    let exact maximum value =
        ExactText.tryCreate maximum value |> requireOk "exact text"

    let working =
        exact 16_384L work |> NonBlankText.tryCreate |> requireOk "working directory"

    try
        use store =
            AgentSession.create
                storeDirectory
                (exact resolved.content.maxInlineUtf8Bytes "profile")
                working
                (Instant 1L)
                resolved.content
            |> requireOk "store"

        let backend =
            ShellWorker.Backend(
                Path.Combine(storeDirectory, "shell-sessions"),
                "/bin/sh",
                [ "-c" ],
                oneActiveSession,
                store
            )

        use ready = new CountdownEvent(8)
        use start = new ManualResetEventSlim(false)

        let calls =
            [| for index in 1..8 do
                   let operation =
                       OperationId.derive [ "concurrent-start"; string index ] |> requireOk "operation"

                   Task.Run(fun () ->
                       ready.Signal() |> ignore
                       start.Wait()

                       backend.StartAsync(operation, work, "sleep 30", 0, CancellationToken.None)
                       |> _.GetAwaiter().GetResult()) |]

        ready.Wait()
        start.Set()
        let results = Task.WhenAll(calls).GetAwaiter().GetResult()

        let started =
            results
            |> Array.choose (function
                | Ok snapshot -> Some snapshot
                | Error _ -> None)

        for index, snapshot in Array.indexed started do
            let termination =
                OperationId.derive [ "concurrent-cleanup"; string index ]
                |> requireOk "termination"

            backend.TerminateAsync(termination, ShellSnapshot.session snapshot, 3000, CancellationToken.None)
            |> _.GetAwaiter().GetResult()
            |> requireOk "termination"
            |> ignore

        Expect.equal started.Length 1 "concurrent starts acquire the single physical slot atomically"
    finally
        if Directory.Exists root then
            Directory.Delete(root, true)

let ``one live shell session accepts successive interactions`` () =
    if not (OperatingSystem.IsLinux()) then
        skiptest "the durable shell adapter requires Linux process ownership"

    let root =
        Path.Combine(Path.GetTempPath(), "galatea-shell-lifetime-test-" + Guid.NewGuid().ToString("N"))

    let work = Path.Combine(root, "work")
    let storeDirectory = Path.Combine(root, "store")
    Directory.CreateDirectory work |> ignore
    let resolved = LimitWiring.resolveLimits HostConfig.defaults |> requireOk "limits"

    let exact maximum value =
        ExactText.tryCreate maximum value |> requireOk "exact text"

    let working =
        exact 16_384L work |> NonBlankText.tryCreate |> requireOk "working directory"

    let mutable session = None

    try
        use store =
            AgentSession.create
                storeDirectory
                (exact resolved.content.maxInlineUtf8Bytes "profile")
                working
                (Instant 1L)
                resolved.content
            |> requireOk "store"

        let backend =
            ShellWorker.Backend(
                Path.Combine(storeDirectory, "shell-sessions"),
                "/bin/sh",
                [ "-c" ],
                singleSessionLimit,
                store
            )

        let start = OperationId.derive [ "start" ] |> requireOk "start operation"

        let started =
            backend.StartAsync(
                start,
                work,
                "while IFS= read -r line; do printf '%s' \"$line\"; done",
                1000,
                CancellationToken.None
            )
            |> _.GetAwaiter().GetResult()
            |> requireOk "start"

        let handle = ShellSnapshot.session started
        session <- Some handle

        for index in 1..2 do
            let operation =
                OperationId.derive [ "interact"; string index ]
                |> requireOk "interact operation"

            backend.InteractAsync(
                operation,
                handle,
                Some(Utf8.encode (sprintf "input-%d\n" index)),
                false,
                1000,
                CancellationToken.None
            )
            |> _.GetAwaiter().GetResult()
            |> requireOk (sprintf "interaction %d" index)
            |> ignore

        let terminate =
            OperationId.derive [ "terminate" ] |> requireOk "terminate operation"

        backend.TerminateAsync(terminate, handle, 3000, CancellationToken.None)
        |> _.GetAwaiter().GetResult()
        |> requireOk "terminate"
        |> ignore

        session <- None
    finally
        if Directory.Exists root then
            Directory.Delete(root, true)

let tests =
    testList
        "Galatea.App.ShellTests"
        [ testList
              "integration"
              [ testCase
                    "shell keeps one durable session across adapter reconstruction"
                    ``shell keeps one durable session across adapter reconstruction``
                testCase
                    "completed shell sessions do not consume active capacity"
                    ``completed shell sessions do not consume active capacity``
                testCase
                    "concurrent shell starts share one active capacity gate"
                    ``concurrent shell starts share one active capacity gate``
                testCase
                    "one live shell session accepts successive interactions"
                    ``one live shell session accepts successive interactions`` ] ]
