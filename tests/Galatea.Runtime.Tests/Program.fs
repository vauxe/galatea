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
              StrictJsonTests.tests
              MetadataPathTests.tests
              SessionListTests.tests
              MessageAdmissionTests.tests
              ChangeSignalTests.tests
              TurnCommitTests.tests
              CommittedHistoryTests.tests
              ToolLoopTests.tests
              SchedulingTests.tests
              ContentTests.tests
              HistoryTests.tests
              CompactionTests.tests
              RetentionTests.tests
              BackupTests.tests
              DelegationTests.tests
              GoalTests.tests
              GoalLoopTests.tests
              TaskRecoveryTests.tests
              ContractTests.tests ])
