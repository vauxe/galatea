module Galatea.App.TestSuites

open Expecto

let tests =
    testList
        "Galatea.App.TestSuites"
        [ ConfigTests.tests
          DockerSandboxTests.tests
          AgentPluginsTests.tests
          AgentActivationTests.tests
          ToolRegistryTests.tests
          SkillsTests.tests
          StateToolsTests.tests
          LocalFileToolTests.tests
          ShellTests.tests
          PeerMessagingTests.tests
          SubagentTests.tests
          DecisionProjectionTests.tests
          ProviderBoundaryTests.tests
          McpTests.tests
          AgentHostTests.tests ]
