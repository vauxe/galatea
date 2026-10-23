module Galatea.Runtime.TestMain

open Expecto
open Galatea.TestSupport

[<EntryPoint>]
let main argv =
    usePhysicalTempRoot ()

    match validateKnownTestFilter argv with
    | Some code -> code
    | None ->
        runTestsWithCLIArgs
            expectoDefaults
            argv
            (testList
                "Galatea.Runtime"
                [ SessionListTests.tests
                  NativeTests.tests
                  SchedulingTests.tests
                  ContentTests.tests
                  RecallTests.tests
                  CompactionTests.tests
                  RetentionTests.tests
                  BackupTests.tests
                  DeferredTests.tests
                  DelegationTests.tests
                  GoalTests.tests
                  GoalLoopTests.tests
                  IntegratedTests.tests
                  ContractTests.tests ])
