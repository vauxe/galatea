module Galatea.App.RequestDigestGoldenTests

open Galatea.Core
open Expecto
open Galatea.Protocol
open Galatea.App.Backend

let private selector effort =
    MessageTarget.Selector(
        "main",
        { SessionSetup.empty with
            reasoning_effort = effort
        }
    )

let private plain =
    {
        id = "request"
        text = "你好🌊"
        target = selector Change.Keep
        attachments = []
        non_interactive = false
        context_only = false
        json_schema = None
        command = None
        admission = MessageAdmission.Default
    }

let private withSetup setup =
    { plain with
        target = MessageTarget.Selector("main", setup)
    }

let private binding =
    { BindingRequest.empty with
        model = Some "模型"
        reasoning_effort = Change.Clear
    }

let private idleOverrides binding budget =
    { plain with
        target = MessageTarget.Session "main"
        admission =
            MessageAdmission.RequireIdle(
                Some
                    {
                        binding = binding
                        max_budget = budget
                    }
            )
    }

let private extraDirectories =
    [
        {
            path = "/extra/docs"
            access = WorkspaceAccess.ReadOnly
        }
        {
            path = "/extra/output"
            access = WorkspaceAccess.ReadWrite
        }
    ]

let private selectorWithExtraDirs directories =
    { plain with
        target =
            MessageTarget.Selector(
                "main",
                { SessionSetup.empty with
                    extra_dirs = Some directories
                }
            )
    }

let private idleWithExtraDirs directories =
    idleOverrides
        (Some
            { binding with
                extra_dirs = Some directories
            })
        None

let tests =
    testList
        "IPC requestDigest golden/unit"
        [
            testCase "turn interactivity and escalation overrides participate in request identity"
            <| fun () ->
                let requests =
                    [
                        plain
                        { plain with non_interactive = true }
                        for policy in [ EscalationPolicy.Auto; EscalationPolicy.Ask; EscalationPolicy.Deny ] do
                            withSetup
                                { SessionSetup.empty with
                                    escalation = Some policy
                                }

                            idleOverrides
                                (Some
                                    { binding with
                                        escalation = Some policy
                                    })
                                None
                    ]

                Expect.equal
                    (requests |> List.map AgentRequests.requestDigest |> List.distinct |> List.length)
                    requests.Length
                    "distinct requests"
            for label, expected, request in
                [
                    "selector and omitted effort",
                    "eaf2694408182222065e6e362b420184fbb3995ab55c351a92d1e5a80c98a7b5",
                    plain
                    "session_id",
                    "3e95ca0cdd65994c5b8a51409a29586cdf5128350ebf36c91735efcab718b47f",
                    { plain with
                        target = MessageTarget.Session "main"
                    }
                    "attachments A B",
                    "83c8fe514ebe66a9976c097ff278261b76b3da8c17d0b0d2b411ce527794353b",
                    { plain with
                        attachments = [ "a.png"; "b.jpg" ]
                    }
                    "attachments B A",
                    "a803dc56bafafe727a504ff5d5e2fdf51bb29abaee1c972ce7ff7c268ba3e4ff",
                    { plain with
                        attachments = [ "b.jpg"; "a.png" ]
                    }
                    "clear effort",
                    "94ee4790ba26cca1ca7b3edc9ccfd22ff5a5198c0f9e1b9ab858da610a96a5d7",
                    { plain with
                        target = selector Change.Clear
                    }
                    "set effort",
                    "c6be2abf7cc6387e9c751a6b2ebc0147403808e47b93b1e00e6aa3cfd0f8cf45",
                    { plain with
                        target = selector (Change.Set "high")
                    }
                    "worktree requested",
                    "5bbb9d8f6019baa47e107e927701c88f65acf405fd1e779e74edf7bc8fa95bf3",
                    { plain with
                        target =
                            MessageTarget.Selector(
                                "main",
                                { SessionSetup.empty with
                                    worktree = Some true
                                }
                            )
                    }
                    "worktree explicitly disabled",
                    "5ada6248c8291570da25062894d3fdc10dcb8a21376e85cdbe30e44b883212c0",
                    { plain with
                        target =
                            MessageTarget.Selector(
                                "main",
                                { SessionSetup.empty with
                                    worktree = Some false
                                }
                            )
                    }
                    "idle overrides",
                    "7c5db0c0d36cc6078e6677178873c0846f75872122614a23baa157d5c4d1b200",
                    idleOverrides (Some binding) (Some 123L)
                    "idle binding only",
                    "ec93ba0be55d51b204f88fbeec2ffbd1ab5c953922aed30529f2bad0d5afd1f5",
                    idleOverrides (Some binding) None
                    "idle max_budget only",
                    "8be406a3ca81e075f049731f6327dfb424c4b1ae8b4e41a633a5cff1c4b12d4b",
                    idleOverrides None (Some 123L)
                    "selector with explicitly empty extra directories",
                    "9035787268a690f48e45e79b0cb0511b0b16fc6c07a2d34d175f4a17881c1c6c",
                    selectorWithExtraDirs []
                    "selector with extra directories",
                    "de60ca61c9a8ded27ec5ba19e6b737e2803c8066fdd208ce1d0ff2ad60a3efd4",
                    selectorWithExtraDirs extraDirectories
                    "idle binding clears extra directories",
                    "3e2f9d1356f0ea04500364b2e793808d2a306f5eeabbe83b36036878663fc9db",
                    idleWithExtraDirs []
                    "idle binding replaces extra directories",
                    "a3624a3166da60a61aa68aa125923bb99f62e6a0d763c8791aba3101cd6ee0de",
                    idleWithExtraDirs extraDirectories
                    "JSON schema",
                    "5bb3c504dd3184e33a9b77db902b07f62fc01e6b3dfbecee831998912963f4f9",
                    { plain with
                        json_schema = Some """{"type":"object"}"""
                    }
                    "session title",
                    "89b55a1e97b63cff0b982e4d4c24844ac5c72947c7fde08f264962f12730a752",
                    withSetup
                        { SessionSetup.empty with
                            title = Some " 回顾🌊 "
                        }
                ] do
                testCase label
                <| fun () -> Expect.equal (AgentRequests.requestDigest request) expected label
        ]
