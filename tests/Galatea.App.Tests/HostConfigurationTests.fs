module Galatea.App.HostConfigurationTests

open Expecto
open System.IO
open Galatea.App.Tools

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let tests =
    testList
        "host configuration"
        [ testList
              "unit"
              [ testCase "Session model resolution refuses invalid profiles and retains each binding"
                <| fun () ->
                    let settings: Galatea.Agent.Settings =
                        { providerProfile = Some "invalid JSON"
                          instructions = None
                          model = "first"
                          effort = Some "low"
                          directory = "/tmp"
                          tools = Set.empty
                          mode = Galatea.Agent.PermissionMode.Auto }

                    Expect.isError (Config.sessionModel settings) "malformed storage is a refusal"

                    let config =
                        Config.parse
                            """{"providers":{"main":{"kind":"openai","key_env":"KEY"}},"model":{"provider":"main","model":"default"}}"""
                        |> ok

                    let profile = Config.snapshotModel config.model

                    let first =
                        { settings with
                            providerProfile = profile }

                    let second =
                        { first with
                            model = "second"
                            effort = Some "high" }

                    let resolve settings =
                        Config.sessionModel settings |> ok |> Option.get

                    Expect.equal
                        ((resolve first).model, (resolve first).reasoningEffort)
                        ("first", Some "low")
                        "first binding"

                    Expect.equal
                        ((resolve second).model, (resolve second).reasoningEffort)
                        ("second", Some "high")
                        "shared profile retains new overrides"

                testCase "fixed host limits use their constants"
                <| fun () ->
                    let config = Config.parse """{}""" |> ok
                    Expect.equal config.maxClients HostLimits.maxClients "client bound"
                testCase "unsandboxed command policy accepts strict booleans and reloads in existing settings"
                <| fun () ->
                    for source in
                        [ "{}"
                          """{"permissions":{}}"""
                          """{"permissions":{"allow_unsandboxed":true}}""" ] do
                        Expect.isTrue (Config.parse source |> ok).permissions.allowUnsandboxed source

                    let disabled = """{"permissions":{"allow_unsandboxed":false}}"""
                    Expect.isFalse (Config.parse disabled |> ok).permissions.allowUnsandboxed "explicitly disabled"

                    for invalid in [ "null"; "0"; "\"false\""; "[]"; "{}" ] do
                        Expect.isError
                            (Config.parse ("""{"permissions":{"allow_unsandboxed":""" + invalid + "}}"))
                            invalid

                    Fixtures.withDirectorySync "galatea-command-scope-" (fun data ->
                        let state = ClientSettings.State(data, Config.parse "{}" |> ok)

                        let save (text: string) =
                            File.WriteAllText(Path.Combine(data, "config.json"), text)

                        save disabled
                        state.Reload() |> ok |> ignore

                        Expect.isFalse
                            state.Current.permissions.allowUnsandboxed
                            "live snapshot reflects the strict switch"

                        save "{}"
                        state.Reload() |> ok |> ignore

                        Expect.isTrue
                            state.Current.permissions.allowUnsandboxed
                            "removing the switch restores its default")

                testCase "user hook lists default to empty and accept only the lifecycle fields"
                <| fun () ->
                    Expect.equal (Config.parse "{}" |> ok).hooks HooksConfiguration.empty "default hooks"

                    let parsed =
                        Config.parse
                            """{"hooks":{"pre_tool_use":[{"matcher":"edit | write","command":"true","timeout_ms":1}],"post_tool_use":[{"command":"true"}],"stop":[{"command":"test","timeout_ms":300000}]}}"""
                        |> ok
                        |> _.hooks

                    Expect.equal
                        parsed.preToolUse
                        [ { matcher = Some "edit | write"
                            command = "true"
                            timeoutMs = 1 } ]
                        "tool matcher and minimum timeout"

                    Expect.equal parsed.postToolUse.Head.timeoutMs 15_000 "omitted timeout"
                    Expect.equal parsed.stop.Head.timeoutMs 300_000 "maximum timeout"

                testCase "invalid hook values fail strictly with the JSON path"
                <| fun () ->
                    for event, hook, field in
                        [ "pre_tool_use", """{"command":" "}""", "command"
                          "pre_tool_use", """{"command":"script\u0000"}""", "command"
                          "post_tool_use", """{"command":"true","matcher":" "}""", "matcher"
                          "post_tool_use", """{"command":"true","timeout_ms":0}""", "timeout_ms"
                          "post_tool_use", """{"command":"true","timeout_ms":300001}""", "timeout_ms"
                          "post_tool_use", """{"command":"true","timeout_ms":1.5}""", "timeout_ms"
                          "stop", """{"command":"true","matcher":"*"}""", "matcher"
                          "pre_tool_use", """{"command":"true","shell":"/bin/bash"}""", "shell" ] do
                        let raw = $"""{{"hooks":{{"%s{event}":[%s{hook}]}}}}"""

                        match Config.parse raw with
                        | Error reason -> Expect.stringStarts reason $"$.hooks.%s{event}[0].%s{field}" raw
                        | Ok _ -> failtestf "Accepted invalid hook %s." raw

                    Expect.equal
                        (Config.parse """{"hooks":{"before":[]}}""" |> Result.map ignore)
                        (Error "$.hooks.before is not a known field")
                        "unknown lifecycle name"

                testCase "project configuration cannot declare hooks"
                <| fun () ->
                    Fixtures.withDirectorySync "galatea-project-hooks-" (fun root ->
                        let project = Directory.CreateDirectory(Path.Combine(root, ".galatea")).FullName

                        File.WriteAllText(
                            Path.Combine(project, "config.json"),
                            """{"hooks":{"stop":[{"command":"true"}]}}"""
                        )

                        let data = Path.Combine(root, "data")

                        match Config.projectModel data root (Config.parse "{}" |> ok) with
                        | Error reason ->
                            Expect.stringContains reason "$.hooks is not a known field" "user config owns hooks"
                        | Ok _ -> failtest "project hooks were accepted")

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
                                "{\"provider\":\"openai\","
                            else
                                "{\"provider\":\"openai\",\"model\":\"fixture\"},\"" + section + "\":{"

                        match Config.parse ("{\"model\":" + model + "\"" + field + "\":1}}") with
                        | Error reason ->
                            // The whole `limits` section was removed, so it is unknown before its members are read.
                            let expected =
                                if section = "limits" || section = "tools" then
                                    sprintf "$.%s is not a known field" section
                                else
                                    sprintf "$.%s.%s is not a known field" section field

                            Expect.stringContains reason expected "removed fields are unknown"
                        | Ok _ -> failtestf "Removed field %s.%s was accepted." section field

                    for field in [ "inputs"; "compaction"; "sandbox"; "plugins"; "tools" ] do
                        match
                            Config.parse (
                                "{\"model\":{\"provider\":\"openai\",\"model\":\"fixture\"},\""
                                + field
                                + "\":{}}"
                            )
                        with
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

                    Expect.isNone (Config.parse "{}" |> ok).model "a missing model is valid"
                    failsWith "$.model.provider is required" """{"model":{}}"""

                    failsWith
                        "$.model.max_tokens has the wrong value type"
                        """{"model":{"provider":"openai","max_tokens":"8"}}"""

                    failsWith "$.mcp[1].prefix is required" """{"mcp":[{"prefix":"a","command":"c"},{}]}"""

                testCase "semantic failures name the JSON path and the requirement"
                <| fun () ->
                    let failsWith expected raw =
                        Expect.equal (Config.parse raw |> Result.map ignore) (Error expected) raw

                    failsWith
                        "$.providers.openai-compat.key_env must name an environment variable."
                        """{"providers":{"openai-compat":{"kind":"openai-compat","key_env":"A-B"}},"model":{"provider":"openai-compat","model":"m"}}"""

                    failsWith
                        "$.mcp[1].prefix must use 1 to 32 ASCII letters, digits, or underscores."
                        """{"mcp":[{"prefix":"a","command":"c"},{"prefix":"bad-name","command":"c"}]}"""

                    failsWith
                        "$.model.max_tokens must leave room for input within context_window."
                        """{"providers":{"openai":{"kind":"openai","key_env":"FIXTURE_KEY"}},"model":{"provider":"openai","model":"fixture","max_tokens":10,"context_window":10}}"""

                    failsWith "$.presets is not a known field" """{"presets":{"review":{"model":"fixture"}}}""" ] ]
