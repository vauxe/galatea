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
              [ testCase "inline result configuration has a working default and positive override"
                <| fun () ->
                    Expect.equal (Config.parse """{"model":{"kind":"stub"}}""" |> ok).inlineResultBytes 16384L "default"

                    Expect.equal
                        (Config.parse """{"model":{"kind":"stub"},"tools":{"inline_result_bytes":4096}}"""
                         |> ok)
                            .inlineResultBytes
                        4096L
                        "override"

                    Expect.isError
                        (Config.parse """{"model":{"kind":"stub"},"tools":{"inline_result_bytes":0}}""")
                        "positive bound"
                testCase "configuration rejects removed named checks"
                <| fun () ->
                    for checks in
                        [ "{}"
                          """{"tests":{"command":"./verify"}}"""
                          """{"quality":{"review":{"rubric":"Review","files":["a.fs"]}}}""" ] do
                        match
                            Config.parse ("{\"model\":{\"kind\":\"stub\"},\"tools\":{\"checks\":" + checks + "}}")
                        with
                        | Error reason ->
                            Expect.stringContains reason "checks" "removed configuration is rejected explicitly"
                        | Ok _ -> failtest "Removed named checks were accepted."
                testCase "configuration rejects the removed generic result window"
                <| fun () ->
                    match Config.parse """{"model":{"kind":"stub"},"tools":{"result_window_ms":1000}}""" with
                    | Error reason ->
                        Expect.stringContains reason "no longer supported" "obsolete settings fail explicitly"
                        Expect.stringContains reason "adapter handle" "the error describes the replacement"
                    | Ok _ -> failtest "removed result window must not be ignored"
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
                testCase "configuration rejects the removed automatic observation limit"
                <| fun () ->
                    match Config.parse """{"model":{"kind":"stub"},"limits":{"max_attempts":3}}""" with
                    | Error reason ->
                        Expect.stringContains reason "no longer supported" "obsolete settings fail explicitly"

                        Expect.stringContains
                            reason
                            "resume the Session explicitly"
                            "the error describes the replacement"
                    | Ok _ -> failtest "removed observation limit must not be ignored"
                testCase "configuration rejects removed input adapter settings"
                <| fun () ->
                    for inputs in
                        [ "null"
                          "{}"
                          """{"http":{"listen":"http://127.0.0.1:7341/","principals":{"automation":"TOKEN_ENV"}}}""" ] do
                        let parsed =
                            Config.parse ("{\"model\":{\"kind\":\"stub\"},\"inputs\":" + inputs + "}")

                        match parsed with
                        | Error reason ->
                            Expect.stringContains
                                reason
                                "Unknown configuration field: inputs"
                                "legacy fields fail explicitly"
                        | Ok _ -> failtest "Removed input configuration was accepted."
                testCase "compaction bounds reserve output space and use the default headroom"
                <| fun () ->
                    for output, expected in [ 1000, 15000L; 8000, 12000L ] do
                        let config =
                            Config.parse (
                                $"""{{"model":{{"kind":"stub","context_window":20000,"max_tokens":{output}}}}}"""
                            )
                            |> ok

                        Expect.equal config.context.thresholdTokens expected "default threshold reserves output"
                        Expect.equal config.context.summaryBytes 4096L "default UTF-8 summary bound"

                    for threshold, accepted in [ 19000, true; 19001, false ] do
                        let result =
                            Config.parse (
                                $"""{{"model":{{"kind":"stub","context_window":20000,"max_tokens":1000}},"compaction":{{"threshold_tokens":{threshold}}}}}"""
                            )

                        Expect.equal (Result.isOk result) accepted "threshold can reach the input allowance"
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
                testCase "obsolete compaction settings fail with a replacement instruction"
                <| fun () ->
                    for field in
                        [ "\"model\":\"summary-model\""
                          "\"context_window\":64000"
                          "\"keep_recent_turns\":0" ] do
                        match Config.parse ("{\"model\":{\"kind\":\"stub\"},\"compaction\":{" + field + "}}") with
                        | Ok _ -> failtest "obsolete settings must not be ignored"
                        | Error reason ->
                            Expect.stringContains reason "no longer supported" "migration is explicit"
                            Expect.stringContains reason "Session model" "error explains the replacement" ] ]
