module Galatea.App.TestSuites

open Expecto

let tests =
    testList
        "Galatea.App.TestSuites"
        [ CliTests.tests
          ToolRegistryTests.tests
          StateToolTests.tests
          LocalFileToolTests.tests
          ShellTests.tests
          ProviderTests.tests
          McpTests.tests
          SubagentTests.tests
          PeerMessagingTests.tests
          ConfigExampleTests.tests
          ProductionTests.tests ]
