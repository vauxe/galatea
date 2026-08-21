module Galatea.Runtime.TestSuites

open Expecto

let tests =
    testList
        "Galatea.Runtime.TestSuites"
        [ TypedSchemaTests.tests
          AgentStoreTests.tests
          AgentContentStoreTests.tests
          AgentRetentionTests.tests
          BackupTests.tests
          AgentSessionTests.tests
          AgentHistoryTests.tests
          AgentInspectionTests.tests
          AgentRecallTests.tests
          AgentLoopTests.tests ]
