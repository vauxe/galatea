module Galatea.App.TestSuites

open Expecto

let tests =
    testList
        "Galatea.App.TestSuites"
        [ UtilityTests.tests
          ConfigTests.tests
          MemoryToolTests.tests
          ProviderAdapterTests.tests
          PersistenceTests.tests
          BuiltInToolTests.tests
          BoundaryTests.tests
          ExternalToolTests.tests
          SpawnTests.tests
          McpTests.tests ]
