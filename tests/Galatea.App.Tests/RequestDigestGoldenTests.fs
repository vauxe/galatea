module Galatea.App.RequestDigestGoldenTests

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
        context_only = false
        admission = MessageAdmission.Default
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

let tests =
    testList
        "IPC requestDigest golden/unit"
        [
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
                    "idle overrides",
                    "7c5db0c0d36cc6078e6677178873c0846f75872122614a23baa157d5c4d1b200",
                    idleOverrides (Some binding) (Some 123L)
                    "idle binding only",
                    "ec93ba0be55d51b204f88fbeec2ffbd1ab5c953922aed30529f2bad0d5afd1f5",
                    idleOverrides (Some binding) None
                    "idle max_budget only",
                    "8be406a3ca81e075f049731f6327dfb424c4b1ae8b4e41a633a5cff1c4b12d4b",
                    idleOverrides None (Some 123L)
                ] do
                testCase label
                <| fun () -> Expect.equal (AgentRequests.requestDigest request) expected label
        ]
