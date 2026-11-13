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
                    Expect.equal config.inlineResultBytes HostLimits.inlineResultBytes "inline result bound"
                    Expect.equal config.maxClients HostLimits.maxClients "client bound"
                    Expect.equal config.operationTimeout HostLimits.operationTimeout "operation deadline"
                testCase "configuration rejects removed fields as unknown"
                <| fun () ->
                    for section, field in
                        [ "tools", "checks"
                          "tools", "result_window_ms"
                          "tools", "inline_result_bytes"
                          "tools", "host_approval"
                          "tools", "host_review"
                          "tools", "review"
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
                            Expect.stringContains
                                reason
                                (sprintf "$.%s.%s is not a known field" section field)
                                "removed fields are unknown"
                        | Ok _ -> failtestf "Removed field %s.%s was accepted." section field

                    for field in [ "inputs"; "compaction" ] do
                        match Config.parse ("{\"model\":{\"kind\":\"stub\"},\"" + field + "\":{}}") with
                        | Error reason ->
                            Expect.stringContains
                                reason
                                (sprintf "$.%s is not a known field" field)
                                "removed sections are unknown"
                        | Ok _ -> failtestf "Removed section %s was accepted." field
                testCase "content capacity is independent from history capacity"
                <| fun () ->
                    let config =
                        Config.parse
                            """{"model":{"kind":"stub"},"limits":{"max_content_bytes":0,"max_history_bytes":123}}"""
                        |> ok

                    Expect.equal config.contentBytes (Some 0L) "zero disables new nonempty content"
                    Expect.equal config.historyBytes (Some 123L) "history retains its own budget"
                    let defaults = Config.parse """{"model":{"kind":"stub"}}""" |> ok
                    Expect.isNone defaults.contentBytes "existing configuration stays unlimited"

                    Expect.isError
                        (Config.parse """{"model":{"kind":"stub"},"limits":{"max_content_bytes":-1}}""")
                        "negative capacity refused"
                testCase "compaction threshold reserves output space and uses the default headroom"
                <| fun () ->
                    for output, expected in [ 1000, 15000L; 8000, 12000L ] do
                        let config =
                            Config.parse (
                                $"""{{"model":{{"kind":"stub","context_window":20000,"max_tokens":{output}}}}}"""
                            )
                            |> ok

                        Expect.equal config.context.thresholdTokens expected "default threshold reserves output"
                testCase "delegation presets accept named defaults and reject invalid authority configuration"
                <| fun () ->
                    let config =
                        Config.parse
                            """{"model":{"kind":"openai-responses","model":"main","key_env":"TEST_KEY"},"presets":{"review":{"model":"review","tools":["open"]}}}"""
                        |> ok

                    Expect.equal config.presets["review"].model (Some "review") "model default"
                    Expect.equal config.presets["review"].tools (Some [ "open" ]) "review selects retained reads only"

                    for preset in
                        [ """{"workdir":"relative"}"""
                          """{"read_scope":[]}"""
                          """{"write_scope":[]}"""
                          """{"model":""}"""
                          """{"provider":"another"}"""
                          """{"isolated":true}"""
                          """{"isolated":false}""" ] do
                        Expect.isError
                            (Config.parse ("{\"model\":{\"kind\":\"stub\"},\"presets\":{\"review\":" + preset + "}}"))
                            "bad preset refused"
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
                        "$.tools.authorization.shell must be allow or deny; shell and user questions use their own control contracts."
                        """{"model":{"kind":"stub"},"tools":{"authorization":{"shell":"call"}}}"""

                    failsWith
                        "$.presets.review.workdir must be absolute."
                        """{"model":{"kind":"stub"},"presets":{"review":{"workdir":"relative"}}}""" ] ]
