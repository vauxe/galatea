module Galatea.App.RuntimeEndToEndTests

open Expecto

let tests =
    testList
        "Galatea.App.RuntimeEndToEndTests"
        [ RuntimeScenarioEndToEndTests.tests
          ProviderEndToEndTests.tests
          LiveEndToEndTests.tests
          AgentMcpEndToEndTests.tests
          ConfigExampleTests.tests ]
