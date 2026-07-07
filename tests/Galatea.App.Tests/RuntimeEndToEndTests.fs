module Galatea.App.RuntimeEndToEndTests

open Expecto

let tests =
    testList
        "Galatea.App.RuntimeEndToEndTests"
        [ Galatea.App.RuntimeScenarioEndToEndTests.tests
          Galatea.App.ProviderEndToEndTests.tests
          Galatea.App.LiveEndToEndTests.tests
          Galatea.App.AgentMcpEndToEndTests.tests
          Galatea.App.ConfigExampleTests.tests ]
