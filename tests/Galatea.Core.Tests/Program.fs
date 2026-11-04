module Galatea.Core.TestMain

open Expecto
open Galatea.TestSupport

[<EntryPoint>]
let main argv =
    runTests
        argv
        (testList
            "Galatea.Core"
            [ DomainTests.tests
              ModelContractTests.tests
              TranscriptTests.tests
              GoalTests.tests
              PropertyTests.tests ])
