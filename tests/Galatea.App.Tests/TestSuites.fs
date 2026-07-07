module Galatea.App.TestSuites

open Expecto

let tests =
    testList
        "Galatea.App.TestSuites"
        [ Galatea.App.UtilityTests.tests
          Galatea.App.ConfigTests.tests
          Galatea.App.MemoryToolTests.tests
          Galatea.App.ProviderAdapterTests.tests
          Galatea.App.PersistenceTests.tests
          Galatea.App.BuiltInToolTests.tests
          Galatea.App.BoundaryTests.tests
          Galatea.App.ExternalToolTests.tests
          Galatea.App.SpawnTests.tests
          Galatea.App.McpTests.tests ]
