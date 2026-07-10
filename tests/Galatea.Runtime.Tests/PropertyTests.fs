module Galatea.Runtime.PropertyTests

open Expecto
open Galatea.TestSupport
open Galatea.Core
open Galatea.Runtime

let tests =
    testList
        "Galatea.Runtime.PropertyTests"
        [ testList
              "unit"
              [ testPropertyWithConfig
                    fsConfig
                    "semantic events round-trip through the durable JSON format"
                    (fun (event: Event) -> Json.deserialize<Event> (Json.serialize event) = event)
                testPropertyWithConfig
                    fsConfig
                    "folded state round-trips through the durable JSON format"
                    (fun (state: State) -> Json.deserialize<State> (Json.serialize state) = state) ] ]
