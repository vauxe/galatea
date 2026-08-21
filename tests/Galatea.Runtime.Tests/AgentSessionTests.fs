module Galatea.Runtime.AgentSessionTests

open System
open System.IO
open Expecto
open Galatea.Core
open Galatea.Runtime

let private requireOk label =
    function
    | Ok value -> value
    | Error error -> failtestf "%s failed: %A" label error

let private limits: ContentLimits =
    { maxParts = 4
      maxInlineUtf8Bytes = 4096L
      maxReferencedBytes = 4096L
      maxPreviewUtf8Bytes = 512L }

let private viewLimits: CurrentViewLimits = { maxGoals = 4; maxMemoryItems = 4 }

let private exact value =
    ExactText.tryCreate 4096L value |> requireOk "text"

let private content value =
    StateContent.tryCreate limits [ AgentContent.Text(exact value) ]
    |> requireOk "content"

let private nonBlank value =
    exact value |> NonBlankText.tryCreate |> requireOk "nonblank"

let private directory () =
    Path.Combine(Path.GetTempPath(), "galatea-agent-session-test-" + Guid.NewGuid().ToString("N"))

let ``session persists shared state and independent threads`` () =
    let path = directory ()

    let agentId, defaultThread, childThread =
        use session =
            AgentSession.create 3 path (exact "seed") (nonBlank "/work") (Instant 1L) limits
            |> requireOk "create"

        let initial = AgentSession.read 3 viewLimits session |> requireOk "initial state"
        let agentId = AgentState.agent initial
        let defaultThread = AgentState.defaultThread initial

        let child =
            AgentSession.createThread 3 (nonBlank "/child") session
            |> requireOk "create thread"

        AgentSession.setWorkingDirectory defaultThread (nonBlank "/changed") session
        |> requireOk "change directory"
        |> ignore

        agentId, defaultThread, ThreadContext.id child

    use reopened = AgentSession.openExisting 3 viewLimits path |> requireOk "reopen"
    let state = AgentSession.read 3 viewLimits reopened |> requireOk "reopened state"

    Expect.equal (AgentState.agent state) agentId "agent identity is in the typed state"
    Expect.equal (AgentState.defaultThread state) defaultThread "the default thread remains selected"

    Expect.equal
        (AgentStore.readState reopened |> requireOk "shared state" |> _.revision)
        0L
        "thread lifecycle changes leave the shared-state revision unchanged"

    Expect.isSome
        (AgentSession.readThread childThread reopened |> requireOk "child thread")
        "the added thread is durable"

    Expect.equal
        (AgentSession.readThreadVersion childThread reopened
         |> requireOk "child revision"
         |> Option.map fst)
        (Some 0L)
        "a new thread starts at its own revision zero"

    Expect.equal
        (AgentSession.readThreadVersion defaultThread reopened
         |> requireOk "default revision"
         |> Option.map fst)
        (Some 1L)
        "working-directory changes advance only that thread revision"

    Expect.equal
        (AgentSession.readThread defaultThread reopened
         |> requireOk "default thread"
         |> Option.map (ThreadContext.workingDirectory >> NonBlankText.text >> ExactText.value))
        (Some "/changed")
        "working-directory changes update the same state snapshot"

let ``session validates current views against active limits`` () =
    use session =
        AgentSession.create 3 (directory ()) (exact "seed") (nonBlank "/work") (Instant 1L) limits
        |> requireOk "create"

    let state = AgentSession.read 3 viewLimits session |> requireOk "state"
    let stateRow = AgentStore.readState session |> requireOk "state row"
    let goalId = GoalId.derive [ "session-limit-goal" ] |> requireOk "goal id"

    let views =
        CurrentViews.tryCreate
            viewLimits
            (state |> AgentState.views |> CurrentViews.profile)
            [ Goal.create goalId (content "goal") GoalStatus.Active ]
            []
        |> requireOk "views"

    AgentStore.updateState session stateRow.revision (Codec.encode (AgentState.withViews views state)) 2L
    |> requireOk "store state"

    match AgentSession.read 3 { viewLimits with maxGoals = 0 } session with
    | Error(AgentSessionFailure.InvalidState _) -> ()
    | result -> failtestf "expected active view-limit validation, got %A" result

let tests =
    testList
        "Galatea.Runtime.AgentSessionTests"
        [ testList
              "unit"
              [ testCase
                    "session persists shared state and independent threads"
                    ``session persists shared state and independent threads``
                testCase
                    "session validates current views against active limits"
                    ``session validates current views against active limits`` ] ]
