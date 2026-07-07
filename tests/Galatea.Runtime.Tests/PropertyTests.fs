module Galatea.Runtime.PropertyTests

// Property-based tests for the durable boundary. The serialization round-trips earn their keep: they exercise the
// generic FSharp.SystemTextJson converter across every generated shape (the Part↔ToolOutcome recursion, the pendingToolCalls set,
// deep fixed points) — far past the few hand-written examples.

open Expecto
open Galatea.TestSupport
open Galatea.Core
open Galatea.Runtime
open System.Threading.Tasks

let tests =
    testList
        "Galatea.Runtime.PropertyTests"
        [ testList
              "unit"
              [ testPropertyWithConfig fsConfig "an Event round-trips through the ledger JSON" (fun (e: Event) ->
                    Json.deserialize<Event> (Json.serialize e) = e)

                testPropertyWithConfig
                    fsConfig
                    "the core State round-trips through the snapshot JSON"
                    (fun (s: State) -> Json.deserialize<State> (Json.serialize s) = s)

                testPropertyWithConfig
                    fsConfig
                    "a Command round-trips through the outbox JSON"
                    (fun (command: Command) -> Json.deserialize<Command> (Json.serialize command) = command) ] ]
