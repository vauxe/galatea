module Galatea.Agent.TestMain

open Expecto
open Galatea.TestSupport

[<EntryPoint>]
let main argv =
    match argv with
    | [| "--hold-claim"; directory; root |] -> HostTests.holdClaim directory root
    | _ ->
        runTests
            argv
            (testList
                "Galatea.Agent"
                [ ContextTests.tests
                  PermissionsTests.tests
                  StoreTests.tests
                  TransitionTests.tests
                  HostTests.tests ])
