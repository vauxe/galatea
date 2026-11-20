module Galatea.App.HostConfigurationTests

open Expecto

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let tests =
    testList
        "host configuration"
        [ testList
              "unit"
              [ testCase "fixed host limits use their constants"
                <| fun () ->
                    let config = Config.parse """{"model":{"kind":"stub"}}""" |> ok
                    Expect.equal config.maxClients HostLimits.maxClients "client bound"
                testCase "configuration rejects removed fields as unknown"
                <| fun () ->
                    for section, field in
                        [ "tools", "checks"
                          "tools", "result_window_ms"
                          "tools", "inline_result_bytes"
                          "tools", "host_approval"
                          "tools", "host_review"
                          "tools", "review"
                          "tools", "host_execution"
                          "tools", "approval"
                          "limits", "max_attempts"
                          "limits", "max_running_calls"
                          "limits", "operation_timeout_ms"
                          "model", "max_concurrent_turns"
                          "model", "capabilities" ] do
                        let model =
                            if section = "model" then
                                "{\"kind\":\"stub\","
                            else
                                "{\"kind\":\"stub\"},\"" + section + "\":{"

                        match Config.parse ("{\"model\":" + model + "\"" + field + "\":1}}") with
                        | Error reason ->
                            // The whole `limits` section was removed, so it is unknown before its members are read.
                            let expected =
                                if section = "limits" then
                                    "$.limits is not a known field"
                                else
                                    sprintf "$.%s.%s is not a known field" section field

                            Expect.stringContains reason expected "removed fields are unknown"
                        | Ok _ -> failtestf "Removed field %s.%s was accepted." section field

                    for field in [ "inputs"; "compaction" ] do
                        match Config.parse ("{\"model\":{\"kind\":\"stub\"},\"" + field + "\":{}}") with
                        | Error reason ->
                            Expect.stringContains
                                reason
                                (sprintf "$.%s is not a known field" field)
                                "removed sections are unknown"
                        | Ok _ -> failtestf "Removed section %s was accepted." field
                testCase "structural failures name the JSON path"
                <| fun () ->
                    let failsWith expected raw =
                        Expect.equal (Config.parse raw |> Result.map ignore) (Error expected) raw

                    failsWith "$.model is required" "{}"
                    failsWith "$.model.kind is required" """{"model":{}}"""

                    failsWith
                        "$.model.max_tokens has the wrong value type"
                        """{"model":{"kind":"stub","max_tokens":"8"}}"""

                    failsWith
                        "$.tools.local.root has the wrong value type"
                        """{"model":{"kind":"stub"},"tools":{"local":{"root":true}}}"""

                    failsWith
                        "$.tools.local.enabled is not a known field"
                        """{"model":{"kind":"stub"},"tools":{"local":{"enabled":false}}}"""

                    failsWith
                        "$.mcp[1].prefix is required"
                        """{"model":{"kind":"stub"},"mcp":[{"prefix":"a","command":"c"},{}]}"""

                    failsWith "$.plugins[0] has the wrong value type" """{"model":{"kind":"stub"},"plugins":[1]}"""
                testCase "semantic failures name the JSON path and the requirement"
                <| fun () ->
                    let failsWith expected raw =
                        Expect.equal (Config.parse raw |> Result.map ignore) (Error expected) raw

                    failsWith
                        "$.model.key_env must name an environment variable."
                        """{"model":{"kind":"openai-chat","model":"m","key_env":"A-B"}}"""

                    failsWith
                        "$.mcp[1].prefix must use 1 to 32 ASCII letters, digits, or underscores."
                        """{"model":{"kind":"stub"},"mcp":[{"prefix":"a","command":"c"},{"prefix":"bad-name","command":"c"}]}"""

                    failsWith
                        "$.model.max_tokens must leave room for input within context_window."
                        """{"model":{"kind":"stub","max_tokens":10,"context_window":10}}"""

                    failsWith
                        "$.tools.authorization is not a known field"
                        """{"model":{"kind":"stub"},"tools":{"authorization":{"shell":"call"}}}"""


                    failsWith
                        "$.presets is not a known field"
                        """{"model":{"kind":"stub"},"presets":{"review":{"model":"stub"}}}"""

                    failsWith
                        "$.tools.local.notes is not a known field"
                        """{"model":{"kind":"stub"},"tools":{"local":{"notes":"/notes"}}}""" ] ]
