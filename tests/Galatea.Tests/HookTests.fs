module Galatea.Tests.HookTests

open System
open System.IO
open System.Text.Json
open System.Threading
open Expecto
open Galatea.Engine
open Galatea.TestSupport
open Galatea.Tests.EngineFixture
open Galatea.Tests.Fixtures

let private ct = CancellationToken.None

let private config rules =
    { (Config.parseConfig "{}"B |> ok) with
        preToolUseHooks = rules
        postToolUseHooks = rules
    }

let private request (dir: TempDir) =
    {
        hostEnv =
            Map.ofList
                [
                    "PATH", "/usr/bin:/bin"
                    "LANG", "C"
                    "LD_PRELOAD", "fake.so"
                    "OPENAI_API_KEY", "secret"
                    "GALATEA_SERVER_TOKEN", "secret"
                    "LC_KEY", "secret"
                    "BASH_ENV", "untrusted"
                ]
        cwd = dir.Root
        call =
            {
                id = "call-1"
                name = "edit"
                args = """{"path":"quoted \"value\""}"""
            }
        timeoutMs = None
    }

let private rule command args =
    {
        command = command
        args = args
        matcher = None
    }

let private shell script = rule "sh" [ "-c"; script ]

let private result =
    { output "finished\nresult" with
        isError = true
    }

let private feedback =
    function
    | HookOutcome.Allow value -> value
    | HookOutcome.Block reason
    | HookOutcome.Warn reason -> failtest reason

let tests =
    testList
        "integration.hooks"
        [
            testCaseTask "all, exact and regex matchers accumulate only trimmed stdout in order"
            <| fun () ->
                task {
                    use dir = new TempDir()

                    let hooks =
                        config
                            [
                                shell "echo first; echo ignored >&2"
                                { shell "exit 1" with
                                    matcher = Some "^read$"
                                }
                                { shell "echo second" with
                                    matcher = Some "edit"
                                }
                                shell "echo '   '"
                                { shell "echo third" with
                                    matcher = Some "^(shell|ed.t)$"
                                }
                            ]

                    let! pre = Hooks.runPreToolUse hooks (request dir) ct
                    let! post = Hooks.runPostToolUse hooks (request dir) result ct

                    for value in [ pre; post ] do
                        Expect.equal (feedback value) "first\nsecond\nthird" "feedback"
                }
            testCaseTask "JSON stdin preserves call arguments and post-tool results"
            <| fun () ->
                task {
                    use dir = new TempDir()
                    let req = request dir
                    let hooks = config [ rule "cat" [] ]
                    let! pre = Hooks.runPreToolUse hooks req ct
                    let! post = Hooks.runPostToolUse hooks req result ct

                    for name, value in [ "pre_tool_use", pre; "post_tool_use", post ] do
                        use doc = JsonDocument.Parse(feedback value)
                        let root = doc.RootElement

                        let field (key: string) =
                            root.GetProperty(key).GetString() |> nonNull

                        Expect.equal (field "event") name "phase"
                        Expect.equal (field "toolName", field "callId", field "cwd") ("edit", "call-1", dir.Root) "call"

                        Expect.equal
                            (root.GetProperty("args").GetProperty("path").GetString() |> nonNull)
                            "quoted \"value\""
                            "structured args"

                        if name = "post_tool_use" then
                            Expect.isTrue (root.GetProperty("isError").GetBoolean()) "isError"
                            Expect.equal (field "output") result.content "completed result"
                        else
                            Expect.isFalse (fst (root.TryGetProperty "output")) "no tool output yet"
                }
            testCaseTask "nonzero, missing executable, bad regex and timeouts block pre and warn post"
            <| fun () ->
                task {
                    use dir = new TempDir()

                    let req =
                        { request dir with
                            timeoutMs = Some 250
                        }

                    for failing, expected in
                        [
                            shell "exit 2", "2"
                            shell "echo no >&2; exit 1", "no"
                            shell "echo fallback; echo '   ' >&2; exit 1", "fallback"
                            shell "exit 127", "127"
                            shell "exec sleep 20", "timed out"
                            rule (dir.Path "missing") [], "errno"
                            rule "galatea-missing-hook" [], "not found"
                            { shell "true" with matcher = Some "[" }, ""
                            { shell "true" with
                                matcher = Some "(?=edit)"
                            },
                            ""
                        ] do
                        let hooks = config [ failing; shell "touch unexpected" ]
                        let! pre = Hooks.runPreToolUse hooks req ct
                        let! post = Hooks.runPostToolUse hooks req result ct

                        match pre, post with
                        | HookOutcome.Block reason, HookOutcome.Warn warning ->
                            for detail in [ reason; warning ] do
                                Expect.isNotEmpty detail "diagnostic"
                                Expect.stringContains detail expected "cause"
                        | _ -> failtest "Expected Block followed by Warn"

                        Expect.isFalse (File.Exists(dir.Path "unexpected")) "short circuit"
                }
            testCaseTask "caller cancellation propagates from running pre and post hooks"
            <| fun () ->
                task {
                    let hooks = config [ shell "echo ready > started; exec sleep 30" ]

                    for post in [ false; true ] do
                        use dir = new TempDir()
                        use caller = new CancellationTokenSource()

                        let work =
                            if post then
                                Hooks.runPostToolUse hooks (request dir) result caller.Token
                            else
                                Hooks.runPreToolUse hooks (request dir) caller.Token

                        let! ready = TestWait.Until((fun () -> File.Exists(dir.Path "started")), 3000)
                        caller.Cancel()
                        Expect.isTrue ready "hook started"

                        do!
                            throwsTask<OperationCanceledException>
                                (fun () -> task { let! _ = work.WaitAsync(TimeSpan.FromSeconds 3.) in return () })
                                "caller cancellation reaches the tool loop"
                }
            testCaseTask "host path and environment are isolated from workspace tools and secrets"
            <| fun () ->
                task {
                    use dir = new TempDir()
                    let fake = dir.Write "env" "#!/bin/sh\necho hijacked"
                    File.SetUnixFileMode(fake, enum 0o700)
                    let req = request dir
                    let paths = req.hostEnv.Add("PATH", ".::relative:/usr/bin:/bin")

                    let! run =
                        Hooks.runPreToolUse (config [ rule "env" [] ]) { req with hostEnv = paths } ct

                    let text = feedback run
                    Expect.stringContains text "PATH=/usr/bin:/bin" "absolute host entries"
                    Expect.stringContains text "LANG=C" "allowed"

                    for path in [ ""; ".:./bin" ] do
                        let clean =
                            { req with
                                hostEnv = req.hostEnv.Add("PATH", path)
                            }

                        let! fallback = Hooks.runPreToolUse (config [ rule "env" [] ]) clean ct
                        Expect.equal (feedback fallback) text "system PATH fallback excludes workspace tools"

                    for key in
                        [
                            "hijacked"
                            "OPENAI_API_KEY"
                            "LC_KEY"
                            "GALATEA_SERVER_TOKEN"
                            "LD_PRELOAD"
                            "BASH_ENV"
                        ] do
                        Expect.isFalse (text.Contains key) key

                    let! relative = Hooks.runPreToolUse (config [ rule "./env" [] ]) req ct

                    match relative with
                    | HookOutcome.Block _ -> ()
                    | HookOutcome.Allow _
                    | HookOutcome.Warn _ -> failtest "relative executable accepted"
                }
            testCaseTask "hook feedback never ends in a partial UTF-8 character or an orphan separator"
            <| fun () ->
                task {
                    use dir = new TempDir()
                    let emit text = rule "printf" [ "%s"; text ]

                    for size in [ 65532; 65535 ] do
                        let prefix = String('x', size)
                        let hooks = config [ emit prefix; emit "🌱" ]
                        let! run = Hooks.runPreToolUse hooks (request dir) ct
                        Expect.equal (feedback run) prefix "no space for both newline and the next character"

                    let full = String('x', 65534)
                    let! cut = Hooks.runPreToolUse (config [ emit (full + "🌱") ]) (request dir) ct
                    Expect.equal (feedback cut) full "single hook capture drops incomplete character"
                }
            testCaseTask "hook feedback stops at 64 KiB without stalling"
            <| fun () ->
                task {
                    use dir = new TempDir()

                    let! value =
                        Hooks.runPreToolUse
                            (config [ shell "head -c 1048576 /dev/zero | tr '\\000' x" ])
                            (request dir)
                            ct

                    Expect.equal (feedback value).Length 65536 "feedback bounded"
                }
        ]
