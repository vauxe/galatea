module Galatea.App.ShellTests

open System
open System.IO
open System.Text.Json
open System.Threading
open Expecto
open Galatea.App
open Galatea.Core
open Galatea.Runtime

let private requireOk label =
    function
    | Ok value -> value
    | Error error -> failtestf "%s failed: %A" label error

let private workerLimits =
    ShellWorkerLimits.tryCreate 4096L 4096L 4096L 4096 3000 60_000L 32L 8
    |> requireOk "shell worker limits"

let private localLimits =
    LocalFileLimits.tryCreate 4096L 4096L 256 65_536L 512 16 512L 8 32 65_536L
    |> requireOk "local limits"

let private shellMetadata (content: StateContent) =
    match StateContent.content content with
    | AgentContent.Text metadata :: _ ->
        use document = JsonDocument.Parse(ExactText.value metadata)
        document.RootElement.Clone()
    | value -> failtestf "shell result has no metadata: %A" value

let private shellBody (content: StateContent) =
    match StateContent.content content with
    | [ AgentContent.Text _; AgentContent.Text body ] -> ExactText.value body
    | value -> failtestf "shell result has no inline output: %A" value

let private returnedObservations limits state store =
    AgentHistory.read limits 64 (AgentState.agent state) (AgentState.defaultThread state) store
    |> requireOk "history"
    |> _.items
    |> List.choose (fun item ->
        match HistoryCandidate.kind item, HistoryCandidate.detail item with
        | HistoryCandidateKind.Observation, HistoryDetail.Available content -> Some content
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
        StateContent.tryCreate resolved.content [ AgentContent.Text(exact resolved.content.maxInlineUtf8Bytes value) ]
        |> requireOk "content"

    let working =
        exact 16_384L work |> NonBlankText.tryCreate |> requireOk "working directory"

    let mutable cleanupSession = None

    try
        use store =
            AgentSession.create
                HostConfig.defaults.maximumThreads
                storeDirectory
                (exact resolved.content.maxInlineUtf8Bytes "profile")
                working
                (Instant 1L)
                resolved.content
            |> requireOk "store"

        let localAuthority =
            LocalAuthority.tryCreate root [ storeDirectory ] |> requireOk "local authority"

        let shellAuthority =
            ShellAuthority.tryCreate "/bin/sh" [ "-c" ] localAuthority
            |> requireOk "shell authority"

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

        let state =
            AgentSession.read HostConfig.defaults.maximumThreads resolved.currentViews store
            |> requireOk "state"

        let thread = AgentState.defaultThread state
        let mutable now = 10L

        let clock () =
            now <- now + 1L
            now

        let capabilities =
            EffectCapabilities.tryCreate
                5
                [ EffectCapability.State
                  EffectCapability.Reply
                  EffectCapability.Reminder
                  EffectCapability.Continue
                  EffectCapability.Tool contract ]
            |> requireOk "capabilities"

        let contextSettings: AgentContextSettings =
            { contentLimits = resolved.content
              maximumUtf8Bytes = resolved.maximumContextUtf8Bytes
              maximumHistoryFacts = resolved.maximumHistoryFacts
              instruction = content "decide"
              decisionFormat = content "effects"
              capabilities = capabilities }

        let mutable nextToolInput: string option = None

        let model: AgentModel =
            { adapter = "test-model"
              decide =
                fun _ _ _ ->
                    let effects =
                        match nextToolInput with
                        | Some input ->
                            nextToolInput <- None
                            [ Effect.CallTool(ToolRequest.create contract (content input)) ]
                        | None -> []

                    Decision.tryCreate resolved.decision effects
                    |> requireOk "decision"
                    |> fun decision -> AgentModelResult.Decided(decision, [||])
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
              resolveEffect =
                function
                | Effect.CallTool request when ToolRequest.contract request = contract -> Some registration.handler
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
                (content "invoke shell" |> StateContent.content)
                (clock ())
            |> requireOk "admit"
            |> ignore

            for label in [ "model"; "shell"; "observation" ] do
                AgentLoop.advance (settings ()) store CancellationToken.None
                |> _.GetAwaiter().GetResult()
                |> requireOk label
                |> ignore

            returnedObservations resolved.content state store |> List.last

        let started =
            invoke
                "{\"operation\":\"run\",\"command\":\"IFS= read -r line; printf 'got:%s' \\\"$line\\\"; sleep 30\",\"wait_ms\":100}"

        let startedMetadata = shellMetadata started
        let session = startedMetadata.GetProperty("session").GetString()
        cleanupSession <- Some session
        Expect.equal (startedMetadata.GetProperty("command_state").GetString()) "running" "the command is live"

        registration <- createRegistration ()

        let interacted =
            invoke (
                "{\"operation\":\"interact\",\"session\":"
                + JsonSerializer.Serialize session
                + ",\"input\":\"hello\\n\",\"wait_ms\":1000}"
            )

        Expect.equal (shellBody interacted) "got:hello" "input bytes are exact"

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
                    AgentSession.openExisting HostConfig.defaults.maximumThreads resolved.currentViews storeDirectory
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

let tests =
    testList
        "Galatea.App.ShellTests"
        [ testList
              "integration"
              [ testCase
                    "shell keeps one durable session across adapter reconstruction"
                    ``shell keeps one durable session across adapter reconstruction`` ] ]
