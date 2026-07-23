module Galatea.App.ExternalToolTests

open Expecto
open Galatea.TestSupport

open System
open System.Diagnostics
open System.IO
open System.Text
open System.Text.Json
open System.Text.RegularExpressions
open Galatea.Core
open Galatea.App
open Galatea.App.UnitTestSupport


// ================= ExternalTools: owner-trusted run + provisioning =================

let private provision project host toolAccess =
    toolAccess |> ExternalTools.resolve project |> ExternalTools.provision host

let ``ExternalTools.provision exposes no path-string filesystem capability`` () =
    use host = new ProcessSessions.Host()

    let toolAccess: ToolAccessConfig list =
        [ Run
              { timeoutSec = 10.0
                shell = None
                shellArgs = [] } ]

    let tools, _ = provision (Directory.GetCurrentDirectory()) host toolAccess
    Expect.isTrue (Map.containsKey "run" tools) "the explicit owner-trusted process tool remains available"

    for name in [ "fs_read"; "fs_write"; "fs_edit" ] do
        Expect.isFalse (Map.containsKey name tools) (name + " must not claim a path-string security boundary")
    // the retired tools are gone — folded into run (search / net), or dropped with the old async-run handle dance
    for gone in [ "fs_list"; "fs_glob"; "fs_grep"; "fetch"; "send"; "run_async"; "run_poll" ] do
        Expect.isFalse (Map.containsKey gone tools) (gone + " must no longer be registered")

let ``ExternalTools.mergeUnique rejects an ambiguous discovered binding`` () =
    use host = new ProcessSessions.Host()

    let provisioned, _ =
        provision
            (Directory.GetCurrentDirectory())
            host
            [ Run
                  { timeoutSec = 10.0
                    shell = None
                    shellArgs = [] } ]

    let duplicate = Map.find "run" provisioned

    match ExternalTools.mergeUnique provisioned [ "run", duplicate ] with
    | Error "run" -> ()
    | Error name -> failtestf "expected the run collision, got %s" name
    | Ok _ -> failwith "catalog construction chose one ambiguous binding by order"

let ``run executes through the resolved shell (unconfined — sandbox set aside), sequences, and refuses bad args; provisioning warns it is unconfined``
    ()
    =
    use host = new ProcessSessions.Host()
    let project = tmpDir ()
    let child = Directory.CreateDirectory(Path.Combine(project, "child")).FullName

    let tools, warnings =
        provision
            project
            host
            [ Run
                  { timeoutSec = 5.0
                    shell = None
                    shellArgs = [] } ]

    Expect.isTrue
        (warnings |> List.exists (fun w -> w.Contains "UNCONFINED"))
        "the owner must be warned run is unconfined"

    let reg = ToolRegistry.create tools
    File.WriteAllText(Path.Combine(project, "project-marker"), "expected")

    // a shell command runs, with sequencing (a && b) in ONE call
    match
        callTool
            reg
            (ToolName "run")
            (ToolArgs
                "{\"command\": \"test -f project-marker && echo project && echo hi && echo warning >&2 && echo bye\"}")
    with
    | Returned parts ->
        use result = JsonDocument.Parse(Format.partsText parts.content)
        let root = result.RootElement
        let output = root.GetProperty("output").GetString()
        Expect.equal (root.GetProperty("session").ValueKind) JsonValueKind.Null "a completed command has no session"
        Expect.equal (root.GetProperty("exitCode").GetInt32()) 0 "the exit code is structured"
        Expect.stringContains output "project" "an omitted cwd runs in the selected project"
        Expect.stringContains output "hi" "should contain"
        Expect.stringContains output "warning" "successful stderr remains observable"
        Expect.stringContains output "bye" "should contain" // the && sequence ran in one round-trip
    | Refused e -> failwith ("run should execute, got Refused: " + refusalText e)

    File.WriteAllText(Path.Combine(child, "cwd-marker"), "expected")

    match
        callTool
            reg
            (ToolName "run")
            (ToolArgs "{\"command\":\"test -f cwd-marker && printf expected\",\"cwd\":\"child\"}")
    with
    | Returned parts ->
        use result = JsonDocument.Parse(Format.partsText parts.content)

        Expect.equal
            (result.RootElement.GetProperty("output").GetString().Trim())
            "expected"
            "relative cwd reaches the child selected from the project baseline"
    | other -> failtestf "a relative project cwd must execute, got %A" other

    match callTool reg (ToolName "run") (ToolArgs "{\"command\": \"printf denied >&2; exit 7\"}") with
    | Returned parts ->
        use result = JsonDocument.Parse(Format.partsText parts.content)
        let root = result.RootElement
        Expect.equal (root.GetProperty("exitCode").GetInt32()) 7 "nonzero exit remains a normal command result"
        Expect.equal (root.GetProperty("output").GetString()) "denied" "exit metadata is not mixed into output"
    | other -> failtestf "a started command must return a structured observation: %A" other

    match callTool reg (ToolName "run") (ToolArgs "{}") with
    | Refused msg -> Expect.stringContains (refusalText msg) "invalid_args" "should contain"
    | Returned _ -> failwith "run with no command must refuse"

type private ProcessView =
    { session: string option
      output: string
      exitCode: int option
      droppedUtf8Bytes: int64
      error: string option }

let private processGrant =
    Run
        { timeoutSec = 5.0
          shell = Some "/bin/sh"
          shellArgs = [ "-c" ] }

let private processView outcome =
    let raw =
        match outcome with
        | Returned { content = [ Text value ] } -> value
        | other -> failtestf "expected a structured process result, got %A" other

    use document = JsonDocument.Parse raw
    let root = document.RootElement
    let session = root.GetProperty "session"
    let exitCode = root.GetProperty "exitCode"
    let error = root.GetProperty "error"

    { session =
        if session.ValueKind = JsonValueKind.Null then
            None
        else
            Some(session.GetString())
      output = root.GetProperty("output").GetString()
      exitCode =
        if exitCode.ValueKind = JsonValueKind.Null then
            None
        else
            Some(exitCode.GetInt32())
      droppedUtf8Bytes = root.GetProperty("droppedUtf8Bytes").GetInt64()
      error =
        if error.ValueKind = JsonValueKind.Null then
            None
        else
            Some(error.GetString()) }

let private processIoArgs session input eof waitMs =
    match input with
    | Some value ->
        JsonSerializer.Serialize
            {| action = "io"
               session = session
               input = value
               eof = eof
               waitMs = waitMs |}
    | None ->
        JsonSerializer.Serialize
            {| action = "io"
               session = session
               eof = eof
               waitMs = waitMs |}

let private processCloseArgs session =
    JsonSerializer.Serialize
        {| action = "close"
           session = session |}

let private processReadUntil registry session (marker: string) (initialOutput: string) =
    let deadline = DateTime.UtcNow + TimeSpan.FromSeconds 5.0
    let output = StringBuilder(initialOutput)

    while not (output.ToString().Contains(marker, StringComparison.Ordinal))
          && DateTime.UtcNow < deadline do
        let view =
            callTool
                registry
                (ToolName ProcessSessions.sessionToolName)
                (ToolArgs(processIoArgs session None false 1000))
            |> processView

        output.Append view.output |> ignore

    let received = output.ToString()
    Expect.stringContains received marker (sprintf "process output before deadline: %A" received)
    received

let private processReadToEnd registry session (initial: ProcessView) =
    let deadline = DateTime.UtcNow + TimeSpan.FromSeconds 5.0
    let output = StringBuilder(initial.output)
    let mutable current = initial

    while current.session.IsSome && DateTime.UtcNow < deadline do
        current <-
            callTool
                registry
                (ToolName ProcessSessions.sessionToolName)
                (ToolArgs(processIoArgs session None false 1000))
            |> processView

        output.Append current.output |> ignore

    Expect.isNone current.session "the process must reach a terminal observation before the deadline"
    output.ToString(), current

let ``process tools publish one strict adaptive pipe protocol`` () =
    use host = new ProcessSessions.Host()
    let tools, _ = provision (Directory.GetCurrentDirectory()) host [ processGrant ]

    Expect.equal
        (tools |> Map.keys |> Set.ofSeq)
        (Set.ofList [ ProcessSessions.runToolName; ProcessSessions.sessionToolName ])
        "one owner grant publishes exactly one start tool and one existing-session tool"

    let runDefinition = (Map.find ProcessSessions.runToolName tools).definition
    use runSchema = JsonDocument.Parse(runDefinition.schema |> Option.get)
    let runRoot = runSchema.RootElement

    Expect.equal
        (runRoot.GetProperty("properties").EnumerateObject()
         |> Seq.map _.Name
         |> Set.ofSeq)
        (Set.ofList [ "command"; "cwd"; "waitMs" ])
        "run properties are exact"

    Expect.equal
        (runRoot.GetProperty("required").EnumerateArray()
         |> Seq.map _.GetString()
         |> Set.ofSeq)
        (Set.singleton "command")
        "run requires only the command"

    Expect.isFalse (runRoot.GetProperty("additionalProperties").GetBoolean()) "run rejects unknown fields"

    let sessionDefinition = (Map.find ProcessSessions.sessionToolName tools).definition
    use sessionSchema = JsonDocument.Parse(sessionDefinition.schema |> Option.get)

    let variants =
        sessionSchema.RootElement.GetProperty("oneOf").EnumerateArray() |> Seq.toList

    Expect.equal variants.Length 2 "run_session has exactly io and close actions"

    let actionOf (variant: JsonElement) =
        variant.GetProperty("properties").GetProperty("action").GetProperty("const").GetString()

    Expect.equal (variants |> List.map actionOf |> Set.ofList) (Set.ofList [ "io"; "close" ]) "actions are exact"

    for variant in variants do
        Expect.isFalse (variant.GetProperty("additionalProperties").GetBoolean()) "each action rejects unknown fields"

        let action = actionOf variant

        let required =
            variant.GetProperty("required").EnumerateArray()
            |> Seq.map _.GetString()
            |> Set.ofSeq

        let properties =
            variant.GetProperty("properties").EnumerateObject()
            |> Seq.map _.Name
            |> Set.ofSeq

        let expectedProperties =
            match action with
            | "io" -> Set.ofList [ "action"; "session"; "input"; "eof"; "waitMs" ]
            | "close" -> Set.ofList [ "action"; "session" ]
            | other -> failtestf "unexpected action %s" other

        Expect.equal properties expectedProperties (action + " properties are exact")
        Expect.equal required (Set.ofList [ "action"; "session" ]) (action + " required fields are exact")

    let registry = ToolRegistry.create tools

    match
        callTool
            registry
            (ToolName ProcessSessions.sessionToolName)
            (ToolArgs "{\"action\":\"io\",\"session\":\"missing\",\"surprise\":true}")
    with
    | Refused refusal -> Expect.equal refusal.code "invalid_args" "invalid shape is rejected before session lookup"
    | other -> failtestf "unknown process arguments must be refused, got %A" other

    match
        callTool
            registry
            (ToolName ProcessSessions.sessionToolName)
            (ToolArgs "{\"action\":\"io\",\"session\":\"missing\"}")
    with
    | Refused refusal -> Expect.equal refusal.code "session_missing" "a valid request distinguishes a missing resource"
    | other -> failtestf "a missing session must be refused, got %A" other

    match
        callTool
            registry
            (ToolName ProcessSessions.runToolName)
            (ToolArgs "{\"command\":\"true\",\"interactive\":true}")
    with
    | Refused refusal -> Expect.equal refusal.code "invalid_args" "fields outside the current run contract are rejected"
    | other -> failtestf "an unsupported run field must be refused, got %A" other

let ``process session uses pipes for one command and accepts stdin`` () =
    use host = new ProcessSessions.Host()
    let tools, _ = provision (Directory.GetCurrentDirectory()) host [ processGrant ]
    let registry = ToolRegistry.create tools

    let opened =
        callTool
            registry
            (ToolName ProcessSessions.runToolName)
            (ToolArgs
                "{\"command\":\"test ! -t 0 && test ! -t 1 && printf 'PIPE_OK\\n'; value=$(cat); printf 'GOT:%s\\n' \\\"$value\\\"\",\"waitMs\":0}")
        |> processView

    let session =
        opened.session
        |> Option.defaultWith (fun () -> failtest "run must yield a live session")

    let send input =
        callTool
            registry
            (ToolName ProcessSessions.sessionToolName)
            (ToolArgs(processIoArgs session (Some input) true 1000))
        |> processView

    processReadUntil registry session "PIPE_OK" opened.output |> ignore

    let pendingRead = host.ExchangeAsync(session, None, false, 100)
    Threading.Thread.Sleep 10

    match host.ExchangeAsync(session, Some "must-not-be-written\n", false, 0).GetAwaiter().GetResult() with
    | Error refusal -> Expect.equal refusal.code "session_busy" "overlap is refused before process I/O"
    | Ok snapshot -> failtestf "a concurrent session action was admitted: %A" snapshot

    pendingRead.GetAwaiter().GetResult() |> ignore
    let replied = send "kept\n"
    let output, completed = processReadToEnd registry session replied
    Expect.stringContains output "GOT:kept" "stdin reaches the command"
    Expect.equal completed.exitCode (Some 0) "the natural exit is structured"

    match
        callTool registry (ToolName ProcessSessions.sessionToolName) (ToolArgs(processIoArgs session None false 0))
    with
    | Refused refusal -> Expect.equal refusal.code "session_missing" "a terminal observation releases the session"
    | other -> failtestf "a terminal session must be released, got %A" other

    let sleeping =
        callTool registry (ToolName ProcessSessions.runToolName) (ToolArgs "{\"command\":\"sleep 30\",\"waitMs\":0}")
        |> processView

    let sleepingSession =
        sleeping.session
        |> Option.defaultWith (fun () -> failtest "sleep must yield a session")

    let closed =
        callTool registry (ToolName ProcessSessions.sessionToolName) (ToolArgs(processCloseArgs sleepingSession))
        |> processView

    Expect.isNone closed.session "close returns only after the command has exited"

let ``run yields instead of hanging when a descendant holds its pipes`` () =
    use host = new ProcessSessions.Host()
    let tools, _ = provision (Directory.GetCurrentDirectory()) host [ processGrant ]
    let registry = ToolRegistry.create tools
    let stopwatch = Stopwatch.StartNew()

    let yielded =
        callTool registry (ToolName ProcessSessions.runToolName) (ToolArgs "{\"command\":\"sleep 2 &\",\"waitMs\":50}")
        |> processView

    stopwatch.Stop()
    Expect.isLessThan stopwatch.Elapsed (TimeSpan.FromSeconds 1.5) "pipe EOF cannot extend the requested wait"

    let session =
        yielded.session
        |> Option.defaultWith (fun () -> failtest "held pipes require a session")

    let closed =
        callTool registry (ToolName ProcessSessions.sessionToolName) (ToolArgs(processCloseArgs session))
        |> processView

    Expect.isNone closed.session "the yielded process observation can be closed"
    Expect.isNone closed.error "intentional reader shutdown is not a capture failure"

let ``pipe capture preserves the EOF timeout instead of reader-cancellation noise`` () =
    use host = new ProcessSessions.Host()
    let tools, _ = provision (Directory.GetCurrentDirectory()) host [ processGrant ]
    let registry = ToolRegistry.create tools

    let terminal =
        callTool
            registry
            (ToolName ProcessSessions.runToolName)
            (ToolArgs "{\"command\":\"sleep 5 & printf '%s\\n' $!\",\"waitMs\":3000}")
        |> processView

    try
        Expect.isNone terminal.session "a completed shell with abandoned pipe writers returns a terminal observation"

        Expect.equal
            terminal.error
            (Some "output pipes did not reach EOF after the command exited; output may be truncated")
            "the first capture failure remains the diagnostic root cause"
    finally
        match Int32.TryParse(terminal.output.Trim()) with
        | true, pid ->
            try
                use child = Process.GetProcessById pid

                if not child.HasExited then
                    child.Kill true
            with _ ->
                ()
        | false, _ -> ()

let ``naturally completed unobserved sessions release live handles and retain terminal snapshots`` () =
    let procFdRoot = "/proc/self/fd"

    if not (Directory.Exists procFdRoot) then
        skiptest "Linux /proc/self/fd is required for the live-handle assertion"
    else
        let markerRoot =
            Path.Combine(Path.GetTempPath(), "galatea-process-markers-" + Guid.NewGuid().ToString "N")

        Directory.CreateDirectory markerRoot |> ignore

        try
            use host = new ProcessSessions.Host()
            let marker = Path.Combine(markerRoot, "shell.pid")
            let release = Path.Combine(markerRoot, "release")

            let command =
                """printf '%s' $$ > "$1"; while [ ! -e "$2" ]; do sleep 0.01; done; printf 'terminal'"""

            let waitUntil detail predicate =
                let deadline = DateTime.UtcNow + TimeSpan.FromSeconds 5.0

                while not (predicate ()) && DateTime.UtcNow < deadline do
                    Threading.Thread.Sleep 10

                Expect.isTrue (predicate ()) detail

            let parentFdTargets () =
                Directory.EnumerateFileSystemEntries(procFdRoot)
                |> Seq.choose (fun path ->
                    try
                        FileInfo(path).LinkTarget |> Option.ofObj
                    with
                    | :? FileNotFoundException
                    | :? IOException -> None)
                |> Set.ofSeq

            let started =
                match
                    host
                        .StartAsync(
                            "/bin/sh",
                            [ "-c"; command; "galatea-process-test"; marker; release ],
                            "",
                            0,
                            TimeSpan.FromSeconds 5.0
                        )
                        .GetAwaiter()
                        .GetResult()
                with
                | Ok snapshot -> snapshot
                | Error refusal -> failtestf "command launch was refused: %s" refusal.detail

            let completedSession =
                started.session
                |> Option.defaultWith (fun () -> failtest "waitMs=0 must yield the live command")

            waitUntil "the shell publishes its pid marker" (fun () -> File.Exists marker)
            let pid = File.ReadAllText(marker).Trim() |> Int32.Parse
            let childFdRoot = Path.Combine("/proc", string pid, "fd")
            waitUntil "the gated shell remains alive" (fun () -> Directory.Exists childFdRoot)

            let childPipeTargets =
                [ 0; 1; 2 ]
                |> List.map (fun descriptor -> FileInfo(Path.Combine(childFdRoot, string descriptor)).LinkTarget)

            Expect.all
                childPipeTargets
                (fun target -> not (isNull target) && target.StartsWith("pipe:[", StringComparison.Ordinal))
                "the child standard streams are pipes"

            let liveParentTargets = parentFdTargets ()

            Expect.all
                childPipeTargets
                (fun target -> Set.contains target liveParentTargets)
                "the live session owns the parent ends of the child standard-stream pipes"

            File.WriteAllText(release, "release")

            waitUntil "the shell exits after the release gate opens" (fun () -> not (Directory.Exists childFdRoot))

            waitUntil
                "natural completion releases this session's stdin, stdout, and stderr pipes before observation"
                (fun () ->
                    let current = parentFdTargets ()

                    childPipeTargets
                    |> List.forall (fun target -> not (Set.contains target current)))

            match host.ExchangeAsync(completedSession, Some "too-late", false, 0).GetAwaiter().GetResult() with
            | Error refusal ->
                Expect.equal refusal.code "stdin_closed" "input after natural completion is proven unexecuted"
            | Ok snapshot -> failtestf "input after natural completion was reported as executed: %A" snapshot

            match host.ExchangeAsync(completedSession, None, false, 0).GetAwaiter().GetResult() with
            | Ok terminal ->
                Expect.isNone terminal.session "the retained observation is terminal"
                Expect.equal terminal.exitCode (Some 0) "the shell exit proof is retained"
                Expect.equal terminal.output "terminal" "unread output survives live-resource release"
            | Error refusal -> failtestf "terminal observation was unavailable: %s" refusal.detail

            match host.ExchangeAsync(completedSession, None, false, 0).GetAwaiter().GetResult() with
            | Error refusal -> Expect.equal refusal.code "session_missing" "a terminal observation is one-shot"
            | Ok snapshot -> failtestf "the terminal session was retained after observation: %A" snapshot
        finally
            try
                Directory.Delete(markerRoot, true)
            with _ ->
                ()

let ``immediate completion never publishes before session registration`` () =
    use host = new ProcessSessions.Host()

    for index in 0..199 do
        let expected = sprintf "fast-%d" index

        match
            host
                .StartAsync("/bin/sh", [ "-c"; sprintf "printf '%s'" expected ], "", 0, TimeSpan.FromSeconds 5.0)
                .GetAwaiter()
                .GetResult()
        with
        | Error refusal -> failtestf "immediate command was refused: %s" refusal.detail
        | Ok started ->
            let observedOutput = StringBuilder(started.output)

            let terminal =
                match started.session with
                | None -> started
                | Some session ->
                    let deadline = DateTime.UtcNow + TimeSpan.FromSeconds 5.0
                    let mutable observed = started

                    while observed.session.IsSome && DateTime.UtcNow < deadline do
                        match host.ExchangeAsync(session, None, false, 10).GetAwaiter().GetResult() with
                        | Ok snapshot ->
                            observedOutput.Append snapshot.output |> ignore
                            observed <- snapshot
                        | Error refusal -> failtestf "immediate session disappeared: %s" refusal.detail

                    observed

            Expect.isNone terminal.session "the immediate command reaches a terminal observation"
            Expect.equal terminal.exitCode (Some 0) "the immediate command exit proof is retained"
            Expect.equal (observedOutput.ToString()) expected "output cannot be published before Host registration"

let ``completed session retention is globally bounded`` () =
    let markerRoot =
        Path.Combine(Path.GetTempPath(), "galatea-completion-cap-" + Guid.NewGuid().ToString "N")

    Directory.CreateDirectory markerRoot |> ignore

    try
        use host = new ProcessSessions.Host()
        let completionLimit = 128

        let sessions =
            [ for index in 0..completionLimit do
                  let marker = Path.Combine(markerRoot, sprintf "%d.pid" index)

                  let command =
                      sprintf "printf '%%s' $$ > %s; read _; sleep 0.1; printf 'retained-%d'" marker index

                  match
                      host
                          .StartAsync("/bin/sh", [ "-c"; command ], "", 0, TimeSpan.FromSeconds 5.0)
                          .GetAwaiter()
                          .GetResult()
                  with
                  | Error refusal -> failtestf "completion-cap command was refused: %s" refusal.detail
                  | Ok snapshot ->
                      let session =
                          snapshot.session
                          |> Option.defaultWith (fun () -> failtest "the stdin wait must yield a live session")

                      yield index, marker, session ]

        let waitUntil detail predicate =
            let deadline = DateTime.UtcNow + TimeSpan.FromSeconds 5.0

            while not (predicate ()) && DateTime.UtcNow < deadline do
                Threading.Thread.Sleep 10

            Expect.isTrue (predicate ()) detail

        waitUntil "each retained command publishes its pid" (fun () ->
            sessions |> List.forall (fun (_, marker, _) -> File.Exists marker))

        for _, _, session in sessions do
            match host.ExchangeAsync(session, Some "\n", false, 0).GetAwaiter().GetResult() with
            | Ok snapshot -> Expect.isSome snapshot.session "the post-read sleep keeps the session live"
            | Error refusal -> failtestf "completion-cap command input was refused: %s" refusal.detail

        let pids =
            sessions
            |> List.map (fun (_, marker, _) -> File.ReadAllText(marker).Trim() |> Int32.Parse)

        let hasExited pid =
            try
                use proc = Process.GetProcessById pid
                proc.HasExited
            with :? ArgumentException ->
                true

        waitUntil "all retained commands exit" (fun () -> pids |> List.forall hasExited)
        Threading.Thread.Sleep 200

        let mutable retained = 0
        let mutable evicted = 0

        for index, _, session in sessions do
            match host.ExchangeAsync(session, None, false, 0).GetAwaiter().GetResult() with
            | Ok terminal ->
                retained <- retained + 1
                Expect.isNone terminal.session "a retained completion is terminal"
                Expect.equal terminal.output (sprintf "retained-%d" index) "the retained terminal payload is intact"
            | Error refusal ->
                Expect.equal refusal.code "session_missing" "only an evicted completion is unavailable"
                evicted <- evicted + 1

        Expect.equal retained completionLimit "only the bounded completion window remains observable"
        Expect.equal evicted 1 "the oldest overflow completion is evicted"
    finally
        try
            Directory.Delete(markerRoot, true)
        with _ ->
            ()

let ``run bounds captured output and reports truncation`` () =
    use host = new ProcessSessions.Host()
    let tools, _ = provision (Directory.GetCurrentDirectory()) host [ processGrant ]
    let registry = ToolRegistry.create tools

    let completed =
        callTool
            registry
            (ToolName ProcessSessions.runToolName)
            (ToolArgs "{\"command\":\"head -c 70000 /dev/zero\",\"waitMs\":5000}")
        |> processView

    Expect.isNone completed.session "the finite command completes within the wait"
    Expect.equal completed.exitCode (Some 0) "exit is structured"
    Expect.equal completed.output.Length 65536 "capture retains exactly the configured tail"
    Expect.equal completed.droppedUtf8Bytes 4464L "truncation reports every discarded UTF-8 byte"

let ``run bounds multibyte output without splitting a Unicode scalar`` () =
    use host = new ProcessSessions.Host()
    let tools, _ = provision (Directory.GetCurrentDirectory()) host [ processGrant ]
    let registry = ToolRegistry.create tools

    let args =
        JsonSerializer.Serialize
            {| command = "awk 'BEGIN { for (i=0; i<30000; i++) printf \"界\" }'"
               waitMs = 5000 |}

    let completed =
        callTool registry (ToolName ProcessSessions.runToolName) (ToolArgs args)
        |> processView

    Expect.equal (Utf8.byteCount completed.output) 65535 "the retained suffix stays within the 65536-byte boundary"
    Expect.equal completed.output.Length 21845 "the retained suffix contains only complete scalars"
    Expect.equal completed.droppedUtf8Bytes 24465L "discard accounting uses the encoded boundary unit"

let ``run preserves supplementary scalars across pipe read boundaries`` () =
    use host = new ProcessSessions.Host()
    let tools, _ = provision (Directory.GetCurrentDirectory()) host [ processGrant ]
    let registry = ToolRegistry.create tools

    let args =
        JsonSerializer.Serialize
            {| command = "printf x; awk 'BEGIN { for (i=0; i<20000; i++) printf \"😀\" }'"
               waitMs = 5000 |}

    let completed =
        callTool registry (ToolName ProcessSessions.runToolName) (ToolArgs args)
        |> processView

    Expect.isNone completed.error "valid UTF-8 remains valid across an internal character-read boundary"
    Expect.equal (Utf8.byteCount completed.output) 65536 "the retained suffix fills the byte boundary exactly"

    Expect.equal
        (Format.scalarCount completed.output)
        16384
        "the retained value contains complete supplementary scalars"

    Expect.equal completed.droppedUtf8Bytes 14465L "the ASCII prefix and oldest scalars are counted in UTF-8 bytes"

let ``run rejects non-UTF-8 process output instead of detecting another encoding`` () =
    use host = new ProcessSessions.Host()
    let tools, _ = provision (Directory.GetCurrentDirectory()) host [ processGrant ]
    let registry = ToolRegistry.create tools

    let completed =
        callTool
            registry
            (ToolName ProcessSessions.runToolName)
            (ToolArgs """{"command":"printf '\\377\\376A\\000'","waitMs":5000}""")
        |> processView

    Expect.isSome completed.error "a UTF-16LE BOM is not an alternate accepted process encoding"
    Expect.equal completed.output "" "invalid encoded bytes never become returned text"

let ``disposing the process host closes its owned command and child`` () =
    let host = new ProcessSessions.Host()
    let ownedProcesses = ResizeArray<Process>()

    try
        let tools, _ = provision (Directory.GetCurrentDirectory()) host [ processGrant ]
        let registry = ToolRegistry.create tools

        let opened =
            callTool
                registry
                (ToolName ProcessSessions.runToolName)
                (ToolArgs "{\"command\":\"sleep 30 & printf '%s %s\\n' $$ $!; wait\",\"waitMs\":0}")
            |> processView

        let session =
            opened.session
            |> Option.defaultWith (fun () -> failtest "run must yield a live session")

        let deadline = DateTime.UtcNow + TimeSpan.FromSeconds 5.0
        let output = StringBuilder(opened.output)
        let pattern = "(?m)^(?<shell>[0-9]+) (?<child>[0-9]+)\\r?$"
        let mutable found = Regex.Match(output.ToString(), pattern)

        while not found.Success && DateTime.UtcNow < deadline do
            let view =
                callTool
                    registry
                    (ToolName ProcessSessions.sessionToolName)
                    (ToolArgs(processIoArgs session None false 1000))
                |> processView

            output.Append view.output |> ignore
            found <- Regex.Match(output.ToString(), pattern)

        Expect.isTrue found.Success (sprintf "shell and child pids are present in %A" output)

        for name in [ "shell"; "child" ] do
            Process.GetProcessById(Int32.Parse found.Groups.[name].Value)
            |> ownedProcesses.Add

        host.Dispose()

        for proc in ownedProcesses do
            Expect.isTrue (proc.WaitForExit 5000) (sprintf "owned process %d must exit" proc.Id)
    finally
        try
            host.Dispose()
        with _ ->
            ()

        for proc in ownedProcesses do
            try
                if not proc.HasExited then
                    proc.Kill true

                proc.Dispose()
            with _ ->
                ()

let tests =
    testList
        "Galatea.App.ExternalToolTests"
        [ testList
              "unit"
              [ testCase
                    "ExternalTools.provision exposes no path-string filesystem capability"
                    ``ExternalTools.provision exposes no path-string filesystem capability``
                testCase
                    "ExternalTools.mergeUnique rejects an ambiguous discovered binding"
                    ``ExternalTools.mergeUnique rejects an ambiguous discovered binding``
                testCase
                    "process tools publish one strict adaptive pipe protocol"
                    ``process tools publish one strict adaptive pipe protocol`` ]
          testList
              "integration"
              [ unixCase
                    "run executes through the resolved shell (unconfined — sandbox set aside), sequences, and refuses bad args; provisioning warns it is unconfined"
                    ``run executes through the resolved shell (unconfined — sandbox set aside), sequences, and refuses bad args; provisioning warns it is unconfined``
                unixCase
                    "process session uses pipes for one command and accepts stdin"
                    ``process session uses pipes for one command and accepts stdin``
                unixCase
                    "run yields instead of hanging when a descendant holds its pipes"
                    ``run yields instead of hanging when a descendant holds its pipes``
                unixCase
                    "pipe capture preserves the EOF timeout instead of reader-cancellation noise"
                    ``pipe capture preserves the EOF timeout instead of reader-cancellation noise``
                unixCase
                    "naturally completed unobserved sessions release live handles and retain terminal snapshots"
                    ``naturally completed unobserved sessions release live handles and retain terminal snapshots``
                unixCase
                    "immediate completion never publishes before session registration"
                    ``immediate completion never publishes before session registration``
                unixCase
                    "completed session retention is globally bounded"
                    ``completed session retention is globally bounded``
                unixCase
                    "run bounds captured output and reports truncation"
                    ``run bounds captured output and reports truncation``
                unixCase
                    "run bounds multibyte output without splitting a Unicode scalar"
                    ``run bounds multibyte output without splitting a Unicode scalar``
                unixCase
                    "run preserves supplementary scalars across pipe read boundaries"
                    ``run preserves supplementary scalars across pipe read boundaries``
                unixCase
                    "run rejects non-UTF-8 process output instead of detecting another encoding"
                    ``run rejects non-UTF-8 process output instead of detecting another encoding``
                unixCase
                    "disposing the process host closes its owned command and child"
                    ``disposing the process host closes its owned command and child`` ] ]
