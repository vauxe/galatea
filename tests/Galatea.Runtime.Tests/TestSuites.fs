module Galatea.Runtime.TestSuites

open Expecto

let tests =
    testList
        "Galatea.Runtime.TestSuites"
        [ SchemaTests.tests
          ContentTests.tests
          AdmissionTests.tests
          FiniteLimitTests.tests
          SchedulerTests.tests
          ReminderTests.tests
          CommitTests.tests
          RecallTests.tests
          RetentionTests.tests
          BackupTests.tests
          LoopTests.tests
          OperationTests.tests
          SubagentRecordTests.tests
          DispatcherTests.tests
          ToolTests.tests ]
