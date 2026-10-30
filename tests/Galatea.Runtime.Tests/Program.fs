module Galatea.Runtime.TestMain

open Expecto
open Galatea.TestSupport

[<EntryPoint>]
let main argv =
    runTests
        argv
        (testList
            "Galatea.Runtime"
            [ SerializationTests.tests
              SessionListTests.tests
              NativeTests.tests
              SchedulingTests.tests
              ContentTests.tests
              HistoryTests.tests
              CompactionTests.tests
              RetentionTests.tests
              BackupTests.tests
              DelegationTests.tests
              GoalTests.tests
              GoalLoopTests.tests
              IntegratedTests.tests
              ContractTests.tests ])
