module Galatea.Agent.HostTests

open Expecto

let runCrashHost = HostE2eTests.runCrashHost

let tests =
    testList
        "host"
        [
            testList "worktree reclamation/integration" HostWorktreesTests.worktreeReclamationTests
            testList "private children/integration" HostPrivateChildrenTests.privateChildTests
            testList "group scheduling/integration" HostGroupsTests.groupTests
            testList "unified host/integration" HostUnifiedTests.unifiedHostTests
            testList "tool discovery/e2e" HostDiscoveryTests.discoveryTests
            testList "todo/unit" HostDelegationTests.todoTests
            HostDelegationTests.delegationPolicyTests
            testList "shared root budget/unit" HostDelegationTests.rootBudgetTests
            testList "cache and hooks/unit" (HostCompactionTests.compactionTests @ HostHooksTests.hookTests)
            HostObservationTests.observationTests
            testList "lifecycle/e2e" (HostLifecycleTests.inlineDeadlineTest :: HostLifecycleTests.lifecycleRegressions)
            testList "tool retirement/integration" [ HostLifecycleTests.retirementTests ]
            testList "compaction/e2e" HostCompactionTests.compactionFallbackTests
            testList "session history/e2e" HostHistoryTests.historyTests
            HostLifecycleTests.yieldTests
            HostUnitTests.tests
            HostBatchTests.tests
            HostBusyTests.tests
            HostE2eTests.tests
            HostIntegrationTests.tests
        ]
