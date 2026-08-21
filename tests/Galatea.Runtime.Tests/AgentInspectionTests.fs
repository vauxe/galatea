module Galatea.Runtime.AgentInspectionTests

open System
open System.IO
open Expecto
open Galatea.Core
open Galatea.Runtime

let private requireOk label =
    function
    | Ok value -> value
    | Error error -> failtestf "%s failed: %A" label error

let private directory () =
    Path.Combine(Path.GetTempPath(), "galatea-inspection-test-" + Guid.NewGuid().ToString("N"))

let ``status inspection reports totals and bounded open work`` () =
    use store = AgentStore.create (directory ()) [| 1uy |] 10L |> requireOk "create"

    AgentStore.appendEvent
        store
        { id = "ready-event"
          position = 1L
          threadId = "thread"
          kind = EventKind.Input
          source = [| 1uy |]
          payloadDigest = PayloadDigest.compute [||]
          payload = [||]
          detailAvailable = true
          state = EventState.Ready
          historyPosition = None
          createdAt = 11L }
    |> requireOk "event"

    let snapshot = AgentInspection.read 8 store |> requireOk "status"

    Expect.equal snapshot.stateRevision 0L "the current state revision is visible"
    Expect.equal snapshot.eventCounts[EventState.Ready] 1L "ready events are counted"
    Expect.equal snapshot.eventCounts[EventState.Settled] 0L "empty states remain explicit"
    Expect.equal (snapshot.pendingEvents |> List.map _.id) [ "ready-event" ] "open event detail is bounded"
    Expect.equal (snapshot.latestEvent |> Option.map _.id) (Some "ready-event") "the latest admitted event is visible"
    Expect.isEmpty snapshot.openOperations "there are no invented operations"

let tests =
    testList
        "Galatea.Runtime.AgentInspectionTests"
        [ testList
              "unit"
              [ testCase
                    "status inspection reports totals and bounded open work"
                    ``status inspection reports totals and bounded open work`` ] ]
