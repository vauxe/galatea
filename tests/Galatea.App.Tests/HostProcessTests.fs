module Galatea.App.HostProcessTests

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Net.Sockets
open System.Runtime.InteropServices
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Galatea.Agent
open Galatea.App.Common
open Galatea.App.Backend
open Galatea.App.Providers
open Galatea.App.Tools
open Galatea.App.Transport
open Galatea.Protocol
open Expecto

[<DllImport("libc", SetLastError = true)>]
extern int private kill(int pid, int signal)

let private waitUntil label predicate =
    task {
        let timer = Stopwatch.StartNew()

        while not (predicate ()) do
            Expect.isLessThan timer.Elapsed (TimeSpan.FromSeconds 15.) ("timeout: " + label)
            do! System.Threading.Tasks.Task.Delay(20)

        return ()
    }

let private parse (text: string) =
    use document = JsonDocument.Parse text
    document.RootElement.Clone()

let private text name (value: JsonElement) =
    if name = "id" || not (fst (value.TryGetProperty "v")) then
        value.GetProperty(name: string).GetString()
    else
        (TestJson.payload value).GetProperty(name: string).GetString()

let private hasId id (value: JsonElement) =
    Galatea.Tui.ClientJson.notificationId value = Some id

let private procfsAlive pid =
    let path = $"/proc/%d{pid}/stat"

    try
        let stat = File.ReadAllText path

        match stat.Substring(stat.LastIndexOf(')') + 2, 1) with
        | "Z"
        | "X" -> false
        | _ -> true
    with
    | :? FileNotFoundException
    | :? DirectoryNotFoundException -> false
    // procfs can lose the process after opening stat but before reading it.
    | :? IOException when not (Directory.Exists(Path.GetDirectoryName path)) -> false

let private alive pid =
    if OperatingSystem.IsMacOS() then
        let gone () =
            kill (pid, 0) = -1 && Marshal.GetLastPInvokeError() = 3 // ESRCH

        if gone () then
            false
        else
            let info =
                ProcessStartInfo("/bin/ps", $"-p %d{pid} -o state=", RedirectStandardOutput = true)

            use ps = Process.Start info |> nonNull

            if not (ps.WaitForExit 3000) then
                ps.Kill()
                ps.WaitForExit()
                failtestf "Timed out inspecting PID %d" pid

            let state = ps.StandardOutput.ReadToEnd().Trim()

            match ps.ExitCode, state with
            | 0, value when value.Length > 0 && not (Seq.exists Char.IsWhiteSpace value) -> value[0] <> 'Z'
            | 1, "" when gone () -> false
            | code, _ -> failtestf "ps failed to inspect PID %d (exit %d, state %O)" pid code state
    else
        procfsAlive pid

let private start = Fixtures.startApp

type private Client(data, work) =
    let socket =
        new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

    let stream =
        try
            socket.Connect(UnixDomainSocketEndPoint(Fixtures.sharedSocketPath data))
            new NetworkStream(socket, ownsSocket = true)
        with _ ->
            socket.Dispose()
            reraise ()

    let reader = new StreamReader(stream, Encoding.UTF8, leaveOpen = true)
    let writer = new StreamWriter(stream, UTF8Encoding(false))

    member _.SendRaw(line: string) =
        writer.WriteLine line
        writer.Flush()

    member this.Send(value: obj) = this.SendRaw(TestJson.text value)

    member _.Until predicate =
        task {
            use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 15.)
            let mutable found = None

            while found.IsNone do
                let! line = reader.ReadLineAsync timeout.Token

                let event =
                    parse (
                        line
                        |> Option.ofObj
                        |> Option.defaultWith (fun () -> failtest "Host closed the socket.")
                    )

                if predicate event then
                    found <- Some event

            return found.Value
        }

    member this.MessageIn id selector message directory =
        task {
            let subscription = "subscribe-" + id
            this.SendRaw(ClientProtocol.encode (Request.Subscribe(subscription, Some selector)))
            let! _ = this.Until(hasId subscription)

            this.Send(
                TestJson.objectValue
                    [
                        "v", box (FrameCodec.version)
                        "type", box ("request")
                        "id", box (id)
                        "op", box ("session.message")
                        "args",
                        box (
                            (TestJson.objectValue
                                [
                                    "text", box (message)
                                    "attachments", box ([]: string list)
                                    "context_only", box (false)
                                    "target",
                                    box (
                                        (TestJson.objectValue
                                            [
                                                "kind", box ("selector")
                                                "selector", box (selector)
                                                "setup", box ((TestJson.objectValue [ "workdir", box (directory) ]))
                                            ])
                                    )
                                ])
                        )
                    ]
            )

            let! receipt = this.Until(hasId id)
            Expect.equal (TestJson.operation receipt) "session.message" (receipt.GetRawText())
            return receipt
        }

    member this.Message id selector message =
        task { return! this.MessageIn id selector message work }

    member this.Detail id target =
        task {
            this.SendRaw(ClientProtocol.encode (Request.GetSession(id, target)))
            let! frame = this.Until(hasId id)
            return (TestJson.payload frame).GetProperty("detail")
        }

    member this.Sessions id =
        task {
            this.Send(
                TestJson.objectValue
                    [
                        "v", box (FrameCodec.version)
                        "type", box ("request")
                        "id", box (id)
                        "op", box ("session.list")
                        "args",
                        box ((TestJson.objectValue [ "include_ended", box (false); "attention_only", box (false) ]))
                    ]
            )

            let! awaited4 = this.Until(hasId id)

            return
                (TestJson.payload (awaited4)).GetProperty("items").GetProperty("entries").EnumerateArray()
                |> Seq.map (fun entry -> entry.GetProperty "summary")
                |> Seq.toList
        }

    member _.Close() =
        try
            writer.Dispose()
        finally
            reader.Dispose()

    interface IDisposable with
        member this.Dispose() = this.Close()

let private withDirectory action =
    task {
        let root = TestPaths.temporaryPath "galatea-host-"

        Directory.CreateDirectory(root, UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute)
        |> ignore

        try
            return! action root
        finally
            Directory.Delete(root, true)
    }

let rec private checkStatusPage (raw: Client) cursor count =
    task {
        raw.SendRaw(ClientProtocol.encode (Request.HostStatus("bounded", cursor, None)))
        let! frame = raw.Until(hasId "bounded")
        let wire = frame.GetRawText()

        Expect.isLessThanOrEqual
            (Encoding.UTF8.GetByteCount wire)
            ClientLimits.maxObjectUtf8Bytes
            "actual reply envelope"

        match ClientProtocol.readFrame ClientLimits.maxObjectUtf8Bytes wire with
        | Ok(ServerFrame.Reply(_, HostReply.HostStatus(page))) ->
            Expect.isLessThanOrEqual
                (Encoding.UTF8.GetByteCount(Protocol.encodeStatus page))
                ClientLimits.maxReplyUtf8Bytes
                "status budget"

            let total = count + page.sessions.Length

            match page.cursor with
            | None -> Expect.equal total 1600 "all rows sent"
            | Some _ -> return! checkStatusPage raw page.cursor total
        | other -> failtestf "Expected status page: %O" other
    }

let private commandWithInput data work arguments (input: string) =
    task {
        use child = start data work arguments
        use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
        let token = deadline.Token

        return!
            Galatea.TestSupport.withAsyncCleanup
                (fun () ->
                    task {
                        let output = child.StandardOutput.ReadToEndAsync token
                        let errors = child.StandardError.ReadToEndAsync token

                        try
                            do! child.StandardInput.WriteAsync(input.AsMemory(), token)
                            child.StandardInput.Close()
                            do! child.WaitForExitAsync token
                            let! stdout = output
                            let! stderr = errors
                            return child.ExitCode, stdout, stderr
                        with :? OperationCanceledException when token.IsCancellationRequested ->
                            return failtestf "Timed out running galatea %s" (String.concat " " arguments)
                    })
                (fun () ->
                    task {
                        if not child.HasExited then
                            child.Kill(true)
                            return! Galatea.TestSupport.TestWait.Exit(child)
                    })
    }

let private command data work arguments = commandWithInput data work arguments ""

let private stopBackgroundHostOnExit data root =
    { new IAsyncDisposable with
        member _.DisposeAsync() =
            ValueTask(
                task {
                    if File.Exists(Fixtures.sharedSocketPath data) then
                        let! code, _, errors = command data root [ "stop" ]

                        if code <> 0 then
                            Expect.stringContains errors "No background host is running" errors
                }
            )
    }

let private stopHost (child: Process) =
    task {
        if not child.HasExited then
            kill (child.Id, 15) |> ignore
            let! awaited6 = Galatea.TestSupport.TestWait.ForExit(child, 10000)

            if not (awaited6) then
                child.Kill(true)
                do! Galatea.TestSupport.TestWait.Exit(child)
                return failtest "foreground shutdown did not complete"
    }

let private waitForHost (host: Process) =
    task {
        use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 15.)
        let exited = host.WaitForExitAsync(deadline.Token)
        let diagnostics = StringBuilder()
        let mutable ready = false
        let mutable draining = false

        try
            while not ready do
                deadline.Token.ThrowIfCancellationRequested()
                let line = host.StandardError.ReadLineAsync(deadline.Token).AsTask()
                let! finished = Task.WhenAny(line :> Task, exited)

                if finished = exited && not draining then
                    draining <- true
                    // Collect buffered stderr even if a descendant still holds the pipe.
                    deadline.CancelAfter(TimeSpan.FromMilliseconds 250.)

                let! message = line

                match Option.ofObj message with
                | None -> failtestf "Host exited before readiness. stderr:\n%O" diagnostics
                | Some message ->
                    diagnostics.AppendLine message |> ignore
                    ready <- message.Contains("Host ready.", StringComparison.Ordinal)
        with :? OperationCanceledException when deadline.IsCancellationRequested ->
            failtestf "Host readiness deadline expired (exited=%b). stderr:\n%O" host.HasExited diagnostics

        deadline.Cancel()
    }

let private mcpFixtureScript =
    """#!/bin/sh
if [ -n "$3" ]; then
  /bin/sh -c 'printf "%s\n" "$$" > "$1"; exec sleep 30' galatea-mcp-child "$3" </dev/null >/dev/null 2>&1 &
  while [ ! -s "$3" ]; do sleep 0.01; done
fi
printf '%s\n' "$$" > "$1"
mode="$2"
while IFS= read -r line; do
  id=$(printf '%s' "$line" | sed -n 's/.*"id":\([0-9][0-9]*\).*/\1/p')
  case "$line" in
    *'"initialize"'*)
      if [ "$mode" = wait ]; then read -r ignored; exit 0; fi
      version=2025-11-25
      if [ "$mode" = bad ]; then version=unsupported; fi
      printf '{"jsonrpc":"2.0","id":%s,"result":{"protocolVersion":"%s","capabilities":{"tools":{}},"serverInfo":{"name":"fixture","version":"1"}}}\n' "$id" "$version"
      ;;
    *'"tools/list"'*)
      case "$mode" in
        tool) tools='[{"name":"hold","description":"Held call","inputSchema":{"type":"object"}}]' ;;
        replacement) tools='[{"name":"updated","description":"Replacement tool","inputSchema":{"type":"object"}}]' ;;
        *) tools='[]' ;;
      esac
      printf '{"jsonrpc":"2.0","id":%s,"result":{"tools":%s}}\n' "$id" "$tools"
      if [ "$mode" = busy ]; then sleep 30; fi
      ;;
    *'"tools/call"'*)
      printf '%s\n' "$$" > "$1.calling"
      while [ ! -e "$4" ]; do sleep 0.01; done
      printf '{"jsonrpc":"2.0","id":%s,"result":{"content":[{"type":"text","text":"old mount completed"}]}}\n' "$id"
      ;;
  esac
done
"""

/// The new core store of an application data directory, opened beside any running host.
let private agentStore (data: string) =
    Galatea.Agent.Store.Open(Path.Combine(data, "agent"))

/// Whether a Session's active path ends with an assistant turn.
let private answered (store: Galatea.Agent.Store) (session: Galatea.Agent.Session) =
    store.Path session.id
    |> List.tryLast
    |> Option.exists (fun message ->
        match message.body with
        | Galatea.Agent.MessageBody.Assistant _ -> true
        | _ -> false)

let private helperProcessTests =
    testList
        "helper launch/unit"
        [
            testCase "a foreign host resolves the app DLL from its dependency paths before its base directory"
            <| fun () ->
                Fixtures.withDirectorySync "helper-locations-" (fun root ->
                    let host = Path.Combine(root, "host")
                    let protocol = Path.Combine(root, "library", "Galatea.Protocol.dll")
                    let app = Path.Combine(root, "application", "Galatea.App.dll")
                    let resolve paths = HelperProcess.hostedAppPath paths host
                    Expect.equal (resolve [ protocol; app ]) app "resolved application dependency"

                    Expect.equal
                        (resolve [ protocol ])
                        (Path.Combine(root, "library", "Galatea.App.dll"))
                        "protocol sibling"

                    Expect.equal (resolve []) (Path.Combine(host, "Galatea.App.dll")) "host base directory")
            testCase "dotnet uses the running host even beside a native apphost"
            <| fun () ->
                Fixtures.withDirectorySync "helper-host-" (fun directory ->
                    let apphost = Path.Combine(directory, "Galatea.App")
                    let dll = apphost + ".dll"
                    File.WriteAllText(apphost, "")

                    for host in [ "/custom SDK/dotnet"; "/custom SDK/DOTNET" ] do
                        Expect.equal
                            (HelperProcess.launchTarget (Some host) dll true)
                            (host, [ dll ])
                            "host and assembly")
            testCase "an aliased muxer uses the installed host/fxr directory"
            <| fun () ->
                Fixtures.withDirectorySync "helper-muxer-" (fun directory ->
                    let host = Path.Combine(directory, "sdk-host")
                    let dll = Path.Combine(directory, "app", "Galatea.App.dll")
                    Directory.CreateDirectory(Path.Combine(directory, "host", "fxr")) |> ignore
                    File.WriteAllText(host, "")
                    Expect.equal (HelperProcess.launchTarget (Some host) dll true) (host, [ dll ]) "muxer and assembly")
            testCase "an apphost named dotnet beside the assembly launches directly"
            <| fun () ->
                Fixtures.withDirectorySync "helper-named-dotnet-" (fun directory ->
                    let host = Path.Combine(directory, "dotnet")
                    let dll = Path.Combine(directory, "Galatea.App.dll")
                    File.WriteAllText(host, "")
                    Expect.equal (HelperProcess.launchTarget (Some host) dll true) (host, []) "native host")
            testCase "single-file helper launch requires the Galatea entry assembly and its executable path"
            <| fun () ->
                for path, isEntry in [ Some "/other/runner", false; None, true; None, false ] do
                    Expect.throwsT<InvalidOperationException>
                        (fun () -> HelperProcess.launchTarget path "" isEntry |> ignore)
                        "single-file executable unavailable"
            testCase "native and single-file launches reuse the current executable"
            <| fun () ->
                Fixtures.withDirectorySync "helper-native-" (fun directory ->
                    let apphost = Path.Combine(directory, "galatea")
                    File.WriteAllText(apphost, "")

                    for assembly in [ Path.Combine(directory, "Galatea.App.dll"); "" ] do
                        Expect.equal
                            (HelperProcess.launchTarget (Some apphost) assembly true)
                            (apphost, [])
                            "native host")
            testCase "a foreign or unknown host uses the sibling apphost when present and dotnet otherwise"
            <| fun () ->
                Fixtures.withDirectorySync "helper-fallback-" (fun directory ->
                    let apphost = Path.Combine(directory, "Galatea.App")
                    let dll = apphost + ".dll"

                    let target host =
                        HelperProcess.launchTarget host dll false

                    for host in [ None; Some "/other/runner" ] do
                        Expect.equal (target host) ("dotnet", [ dll ]) "missing sibling"

                    File.WriteAllText(apphost, "")
                    Expect.equal (target (Some "/other/runner")) (apphost, []) "sibling apphost")
        ]

let private cliTests =
    testList
        "print CLI/unit"
        [
            testCase "worktree commands validate flags and select typed operations"
            <| fun () ->
                let parse args =
                    CliArgs.worktrees (Array.ofList ("worktrees" :: args))

                for args, request, json in
                    [
                        [], WorktreeRequest.List(None, None), false
                        [ "list"; "--json" ], WorktreeRequest.List(None, None), true
                        [ "apply"; "wt" ],
                        WorktreeRequest.Apply(
                            WorktreeId.create "wt",
                            AbsolutePath.create (Directory.GetCurrentDirectory()),
                            false
                        ),
                        false
                        [ "apply"; "wt"; "--json"; "--workdir"; "."; "--reclaim" ],
                        WorktreeRequest.Apply(
                            WorktreeId.create "wt",
                            AbsolutePath.create (Directory.GetCurrentDirectory()),
                            true
                        ),
                        true
                        [ "prune" ], WorktreeRequest.Prune false, false
                        [ "prune"; "--all-sealed"; "--json" ], WorktreeRequest.Prune true, true
                        [ "prune"; "--json"; "--id"; "wt" ], WorktreeRequest.Reclaim(WorktreeId.create "wt"), true
                    ] do
                    Expect.equal (parse args) (Ok(request, json)) "CLI operation"

                for id in
                    [
                        "\n"
                        "a\u0001b"
                        "a/b"
                        "a\\b"
                        ".."
                        "."
                        "a b"
                        "a\u2028b"
                        String.replicate 43 "猫"
                    ] do
                    Expect.isError (parse [ "apply"; id ]) "invalid apply identifier"
                    Expect.isError (parse [ "prune"; "--id"; id ]) "CLI rejects invalid identifier"

                    let wire =
                        (ClientProtocol.encode (
                            Request.Worktree("id", WorktreeRequest.Reclaim(WorktreeId.create "TOKEN"))
                        ))
                            .Replace(TestJson.text "TOKEN", TestJson.text id)

                    Expect.isError (Protocol.decode 1048576 wire) "wire rejects invalid identifier"

                for dir in [ ""; "relative"; "/a\u0000b"; "/a\nb"; "/" + String.replicate 1366 "猫" ] do
                    let wire =
                        (ClientProtocol.encode (
                            Request.Worktree(
                                "id",
                                WorktreeRequest.Apply(WorktreeId.create "wt", AbsolutePath.create ("/TOKEN"), false)
                            )
                        ))
                            .Replace(TestJson.text "/TOKEN", TestJson.text dir)

                    Expect.isError (Protocol.decode 1048576 wire) "wire rejects invalid target directory"

                for size in [ 0; 101 ] do
                    let wire =
                        (ClientProtocol.encode (Request.Worktree("id", WorktreeRequest.List(None, Some 37))))
                            .Replace("37", string<int> size)

                    Expect.isError (Protocol.decode 1048576 wire) "wire bounds page size"

                for args in
                    [
                        [ "apply" ]
                        [ "apply"; "--json" ]
                        [ "apply"; "wt"; "extra" ]
                        [ "apply"; "wt"; "--workdir"; "" ]
                        [ "apply"; "wt"; "--workdir" ]
                        [ "apply"; "wt"; "--workdir"; "--reclaim" ]
                        [ "apply"; "wt"; "--unknown" ]
                        [ "prune"; "--id" ]
                        [ "prune"; "--id"; "--json" ]
                        [ "prune"; "--id"; "wt"; "--all-sealed" ]
                        [ "list"; "extra" ]
                        [ "prune"; "--unknown" ]
                        [ "list"; "--all-sealed" ]
                    ] do
                    Expect.isError (parse args) "invalid worktree arguments"

            testCase "print flags parse to typed selections, output formats, and overrides"
            <| fun () ->
                let cwd = Directory.GetCurrentDirectory()
                let parse args = CliArgs.parse cwd (List.toArray args)

                let parsed args =
                    parse args |> Result.defaultWith failtest

                for print, format, expected in
                    [
                        "-p", "text", PrintFormat.Text
                        "--print", "json", PrintFormat.Json
                        "-p", "stream-json", PrintFormat.StreamJson
                    ] do
                    match parsed [ print; "--output-format"; format; "--"; "-prompt" ] with
                    | CliInvocation.Print options ->
                        Expect.equal options.format expected "format"
                        Expect.equal options.prompt (Some "-prompt") "end of option parsing"
                    | _ -> failtest "Expected a print invocation."

                for flag in [ "-c"; "--continue" ] do
                    match parsed [ flag; "--workdir"; "." ] with
                    | CliInvocation.Attach(SessionSelection.ContinueWorkdir workdir) ->
                        Expect.equal workdir.value (Path.GetFullPath cwd) "target directory is canonical"
                    | _ -> failtest "Expected an interactive continue."

                for flag in [ "-r"; "--resume" ] do
                    Expect.equal
                        (parsed [ flag; "saved" ])
                        (CliInvocation.Attach(SessionSelection.Resume "saved"))
                        "interactive resume"

                match
                    parsed
                        [
                            "-p"
                            "-r"
                            "saved"
                            "prompt"
                            "--workdir"
                            "."
                            "--provider"
                            "mock"
                            "--model"
                            "chosen"
                            "--effort"
                            "high"
                            "--permission-mode"
                            "plan"
                            "--max-budget"
                            "123"
                        ]
                with
                | CliInvocation.Print options ->
                    Expect.equal
                        options.selection
                        (SessionSelection.Resume "saved")
                        "execution targets a stored Session"

                    Expect.equal options.binding.workdir (Some(AbsolutePath.create cwd)) "canonical override"
                    Expect.equal options.binding.provider (Some "mock") "provider"
                    Expect.equal options.binding.model (Some "chosen") "model"
                    Expect.equal options.binding.reasoning_effort (Galatea.Protocol.Change.Set "high") "effort"

                    Expect.equal
                        options.binding.permission_mode
                        (Some Galatea.Protocol.SessionPermissionMode.Plan)
                        "mode"

                    Expect.equal options.budget (Some 123L) "budget"
                    Expect.equal options.format PrintFormat.Text "default output"
                | _ -> failtest "Expected a print invocation."

                for bad in
                    [
                        [ "-p"; "-c"; "-r"; "saved" ]
                        [ "--output-format"; "json"; "-c" ]
                        [ "-p"; "--output-format"; "csv" ]
                        [ "-r" ]
                        [ "-c"; "--model"; "chosen" ]
                        [ "-p"; "--permission-mode"; "unknown" ]
                        [ "-p"; "--max-budget"; "0" ]
                        [ "-p"; "--max-budget"; "9223372036854775808" ]
                        [ "-p"; "--workdir"; "missing-directory-56391" ]
                    ] do
                    Expect.isError (parse bad) (sprintf "refused arguments %O" bad)

            testCase "existing directories with control characters are refused before encoding"
            <| fun () ->
                Fixtures.withDirectorySync "cli-path-" (fun root ->
                    let directory =
                        Directory.CreateDirectory(Path.Combine(root, "invalid\npath")).FullName

                    for flag in [ "-p"; "-c" ] do
                        Expect.isError
                            (CliArgs.parse root [| flag; "--workdir"; directory |])
                            "absolute path validation returns an expected refusal")

            testCase "migrate CLI parses --dry-run positions, end-of-options, help, and rejects invalid arguments"
            <| fun () ->
                let parse args =
                    CliArgs.migrate (Array.ofList ("migrate" :: args))

                for args, expected in
                    [
                        [ "/old"; "/new" ],
                        {
                            oldDirectory = "/old"
                            newDirectory = "/new"
                            dryRun = false
                        }
                        [ "/old"; "/new"; "--dry-run" ],
                        {
                            oldDirectory = "/old"
                            newDirectory = "/new"
                            dryRun = true
                        }
                        [ "--dry-run"; "/old"; "/new" ],
                        {
                            oldDirectory = "/old"
                            newDirectory = "/new"
                            dryRun = true
                        }
                        [ "/old"; "--dry-run"; "/new" ],
                        {
                            oldDirectory = "/old"
                            newDirectory = "/new"
                            dryRun = true
                        }
                        [ "--"; "-old"; "-new" ],
                        {
                            oldDirectory = "-old"
                            newDirectory = "-new"
                            dryRun = false
                        }
                        [ "--dry-run"; "--"; "-old"; "-new" ],
                        {
                            oldDirectory = "-old"
                            newDirectory = "-new"
                            dryRun = true
                        }
                    ] do
                    Expect.equal (parse args) (Ok expected) (sprintf "valid migrate args %O" args)

                for bad in
                    [
                        []
                        [ "/old" ]
                        [ "--dry-run" ]
                        [ "--dry-run"; "/old" ]
                        [ "/old"; "/new"; "/extra" ]
                        [ "/old"; "/new"; "--dry-run"; "--dry-run" ]
                        [ "/old"; "/new"; "--unknown" ]
                        [ "--unknown"; "/old"; "/new" ]
                        [ ""; "/new" ]
                        [ "/old"; "   " ]
                        [ "--"; "/old" ]
                        [ "--"; "/old"; "/new"; "/extra" ]
                    ] do
                    Expect.isError (parse bad) (sprintf "invalid migrate args %O" bad)

                Expect.isTrue (CliArgs.isHelp [| "migrate"; "--help" |]) "migrate --help detected"
                Expect.isTrue (CliArgs.isHelp [| "migrate"; "-h" |]) "migrate -h detected"
                Expect.isTrue (CliArgs.isHelp [| "migrate"; "/old"; "/new"; "--help" |]) "trailing --help detected"
                Expect.isFalse (CliArgs.isHelp [| "migrate"; "--"; "--help"; "/new" |]) "-- terminates help detection"

        ]

let private printAdmissionTests =
    testCaseTask "print sends no Cancel after a local send refusal or EOF during admission or retained text"
    <| fun () ->
        task {
            for stage in [ "local refusal"; "admission"; "retained text" ] do
                use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                use output = new StringWriter()
                let incoming = Channel.CreateUnbounded<ServerFrame>()
                let sent = ConcurrentQueue<Request>()
                let mutable canonical = ""

                let connection =
                    { new IClientConnection with
                        member _.Read token =
                            task {
                                let! ready = incoming.Reader.WaitToReadAsync(token)

                                return
                                    if ready then
                                        Some(Ok(incoming.Reader.TryRead() |> snd))
                                    else
                                        None
                            }

                        member _.Reconnect _ =
                            Task.FromResult(Error "unexpected reconnect")

                        member _.Close() = Task.CompletedTask

                        member _.Send(request, _) =
                            sent.Enqueue request

                            match request with
                            | Request.Subscribe(id, target) ->
                                canonical <- SessionTarget.ofSelector target.Value

                                incoming.Writer.TryWrite(ServerFrame.Reply(id, HostReply.Subscribed(Some canonical)))
                                |> ignore

                                Task.FromResult(Ok())
                            | Request.Message message when stage = "local refusal" ->
                                Task.FromResult(
                                    Error
                                        {
                                            owner = ProblemOwner.Request message.id
                                            code = ProblemCode.TooLarge
                                            text = "local refusal"
                                        }
                                )
                            | Request.Message message when stage = "retained text" ->
                                let retained =
                                    MessageContent.Assistant(
                                        {
                                            parts = []
                                            part_count = 1
                                            complete = false
                                        },
                                        None,
                                        []
                                    )

                                [
                                    ServerFrame.Reply(
                                        message.id,
                                        HostReply.Accepted(AdmissionKind.Message, canonical, "input", 1L)
                                    )
                                    ServerFrame.Event(
                                        HostEvent.Message(HistoryResponseFixtures.user canonical "input" None 1L "ok")
                                    )
                                    ServerFrame.Event(
                                        HostEvent.Message
                                            {
                                                session = canonical
                                                id = "assistant"
                                                parent = Some "input"
                                                sequence = 2L
                                                body = retained
                                            }
                                    )
                                ]
                                |> List.iter (fun notification -> incoming.Writer.TryWrite notification |> ignore)

                                Task.FromResult(Ok())
                            | Request.Message _
                            | Request.ReadHistory _ ->
                                incoming.Writer.TryComplete() |> ignore
                                Task.FromResult(Ok())
                            | Request.Control(id, ControlRequest.Cancel _) ->
                                incoming.Writer.TryWrite(
                                    ServerFrame.Reply(id, HostReply.Accepted(AdmissionKind.Control, "session", "", 0L))
                                )
                                |> ignore

                                Task.FromResult(Ok())
                            | _ -> failtest "unexpected request"
                    }

                let options =
                    match CliArgs.parse (Directory.GetCurrentDirectory()) [| "-p"; "ok" |] with
                    | Ok(CliInvocation.Print options) -> options
                    | _ -> failtest "expected print options"

                let! result =
                    PrintClient.run
                        options
                        "ok"
                        (PrintClient.RunOutput(options.format, output))
                        connection
                        deadline.Token

                Expect.equal
                    result
                    (Error(
                        if stage = "local refusal" then
                            "local refusal"
                        else
                            "The host closed the connection."
                    ))
                    "preserve the admission error"

                Expect.equal
                    (sent
                     |> Seq.map (function
                         | Request.Subscribe _ -> "subscribe"
                         | Request.Message _ -> "message"
                         | Request.ReadHistory(_, { view = HistoryReadView.RecordText _ }) -> "record_text"
                         | _ -> "unexpected")
                     |> Seq.toList)
                    [
                        "subscribe"
                        "message"
                        if stage = "retained text" then
                            "record_text"
                    ]
                    "no Cancel was sent"
        }

let private printOptions (format: PrintFormat) =
    match CliArgs.parse (Directory.GetCurrentDirectory()) [| "-p"; "prompt" |] with
    | Ok(CliInvocation.Print options) ->
        { options with
            format = format
            selection = SessionSelection.Resume "session"
        }
    | _ -> failtest "expected print options"

let private scriptedPrintFor (snapshot: SessionDetail) observe handle =
    let incoming = Channel.CreateUnbounded<ServerFrame>()
    let sent = ConcurrentQueue<Request>()

    let emit notification =
        incoming.Writer.TryWrite notification |> ignore

    let connection =
        { new IClientConnection with
            member _.Read token =
                task {
                    let! ready = incoming.Reader.WaitToReadAsync token

                    if ready then
                        let _, notification = incoming.Reader.TryRead()
                        observe notification
                        return Some(Ok notification)
                    else
                        return None
                }

            member _.Reconnect _ =
                Task.FromResult(Error "unexpected reconnect")

            member _.Close() = Task.CompletedTask

            member _.Send(request, _) =
                sent.Enqueue request

                match request with
                | Request.SessionSubscription(id, _) ->
                    emit (ServerFrame.Reply(id, HostReply.Subscribed(Some "session")))
                | Request.GetSession(id, _) -> emit (ServerFrame.Reply(id, HostReply.SessionDetail(snapshot)))
                | Request.ContinueSession(id, _) -> emit (ServerFrame.Reply(id, HostReply.SessionDetail(snapshot)))
                | Request.Control(id, ControlRequest.Cancel _) ->
                    emit (ServerFrame.Reply(id, HostReply.Accepted(AdmissionKind.Control, "session", "", 0L)))
                | _ -> handle emit request

                Task.FromResult(Ok())
        }

    connection, sent

let private scriptedPrint =
    scriptedPrintFor (QueryResponseFixtures.snapshot "session")

let private printOutputTests =
    let input =
        ServerFrame.Event(HostEvent.Message(HistoryResponseFixtures.user "session" "input" None 1L "prompt"))

    let snapshot = QueryResponseFixtures.snapshot "session"
    let idle = ServerFrame.Event(HostEvent.Session snapshot)
    let finished = ServerFrame.Event(HostEvent.TurnFinished("session", "input"))

    let committed id text calls =
        ServerFrame.Event(
            HostEvent.Message(HistoryResponseFixtures.assistant "session" id (Some "input") 2L text calls)
        )

    let delta text =
        ServerFrame.Event(HostEvent.Delta("session", Some "input", false, text))

    testList
        "print committed output/unit"
        [
            testCaseTask "same-ID wrong operation ends a CLI wait immediately" (fun () ->
                task {
                    let connection, _ =
                        scriptedPrint ignore (fun emit _ -> emit (ServerFrame.Reply("q", HostReply.Quitting)))

                    use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 2.)

                    let! reply =
                        CliRequest.send connection deadline.Token (Request.HostStatus("q", None, None))

                    Expect.equal reply (Error Response.mismatch) "owned protocol error"
                })

            testCaseTask "print refuses a resumed Group member before sending a private message"
            <| fun () ->
                task {
                    use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 3.)
                    use writer = new StringWriter()

                    let connection, sent =
                        scriptedPrintFor
                            { snapshot with
                                group_id = Some "group"
                            }
                            ignore
                            (fun _ _ -> failtest "unexpected request")

                    let options =
                        { printOptions PrintFormat.Text with
                            selection = SessionSelection.Resume "session"
                        }

                    let! result =
                        PrintClient.run
                            options
                            "private"
                            (PrintClient.RunOutput(PrintFormat.Text, writer))
                            connection
                            deadline.Token

                    Expect.isError result "membership refuses print input"

                    Expect.isFalse
                        (sent
                         |> Seq.exists (function
                             | Request.Message _ -> true
                             | _ -> false))
                        "no private request submitted"
                }
            testCaseTask "print continue requests one exact standalone root from the host"
            <| fun () ->
                task {
                    let workdir =
                        Galatea.App.Common.HostFilePath.resolveRealPath (Path.GetTempPath())
                        |> Result.defaultWith failtest

                    let root =
                        { snapshot with
                            workspace = WorkspaceSnapshot.Dir(workdir, SnapshotAccess.ReadWrite)
                        }

                    let connection, requests =
                        scriptedPrintFor root ignore (fun _ _ -> failtest "unexpected request")

                    let! result =
                        PrintClient.resolveWith
                            ignore
                            connection
                            CancellationToken.None
                            (SessionSelection.ContinueWorkdir(AbsolutePath.create workdir))

                    for detail in
                        [
                            { root with
                                workspace =
                                    WorkspaceSnapshot.Dir(
                                        Path.GetPathRoot(workdir) |> nonNull,
                                        SnapshotAccess.ReadWrite
                                    )
                            }
                            { root with
                                state = SessionRunState.Closed
                            }
                            { root with parent = Some "parent" }
                            { root with root = "other-root" }
                            { root with group_id = Some "group" }
                        ] do
                        let changed, sent =
                            scriptedPrintFor detail ignore (fun _ _ -> failtest "unexpected request")

                        let options =
                            { printOptions PrintFormat.Text with
                                selection = SessionSelection.ContinueWorkdir(AbsolutePath.create workdir)
                            }

                        use writer = new StringWriter()

                        let! rebound =
                            PrintClient.run
                                options
                                "private"
                                (PrintClient.RunOutput(PrintFormat.Text, writer))
                                changed
                                CancellationToken.None

                        Expect.isError rebound "the reply disqualified the selected root"

                        Expect.isFalse
                            (sent
                             |> Seq.exists (function
                                 | Request.Message _ -> true
                                 | _ -> false))
                            "no prompt sent"

                    Expect.equal result (Ok(Some root)) "one eligible Session"

                    match List.ofSeq requests with
                    | [ Request.ContinueSession(_, path) ] ->
                        Expect.equal path.value workdir "one request for the canonical directory"
                    | other -> failtestf "Expected one continuation request, got %O" other
                }
            for stage in [ "complete"; "missing commit"; "invalid retained range" ] do
                testCaseTask ("JSON uses only verified commits with " + stage)
                <| fun () ->
                    task {
                        use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                        use writer = new StringWriter()
                        let first = "✅ verified "
                        let chunk = String.replicate 4096 "😀"
                        let tail = "tail"
                        let length = int64 (Encoding.UTF8.GetByteCount(chunk + tail))

                        let retained =
                            ServerFrame.Event(
                                HostEvent.Message
                                    {
                                        session = "session"
                                        id = "retained"
                                        parent = Some "input"
                                        sequence = 3L
                                        body =
                                            MessageContent.Assistant(
                                                {
                                                    parts = [ HistoryPart.Text "truncated preview" ]
                                                    part_count = 1
                                                    complete = false
                                                },
                                                None,
                                                []
                                            )
                                    }
                            )

                        let handle emit request =
                            match request with
                            | Request.Message message ->
                                [
                                    ServerFrame.Reply(
                                        message.id,
                                        HostReply.Accepted(AdmissionKind.Message, "session", "input", 1L)
                                    )
                                    input
                                    delta "this is corrupted and partial"
                                    committed "first" first []
                                    delta "another uncommitted delta"
                                    if stage <> "missing commit" then
                                        retained
                                    idle
                                    ServerFrame.Event(HostEvent.TurnFinished("session", "older"))
                                    finished
                                    committed "other" "other client reply" []
                                ]
                                |> List.iter emit
                            | Request.ReadHistory(id,
                                                  {
                                                      view = HistoryReadView.RecordText(record, field, range)
                                                  }) ->
                                let start, ending, complete, text =
                                    match range.offset with
                                    | 0L -> 0L, 16_384L, false, chunk
                                    | 16_384L ->
                                        let start =
                                            if stage = "invalid retained range" then
                                                16_383L
                                            else
                                                16_384L

                                        start, length, true, tail
                                    | _ -> failtest "unexpected read cursor"

                                Expect.equal record (RecordId.create "retained") "reads the committed assistant record"
                                Expect.equal field RecordField.Text "reads the assistant text field"

                                emit (
                                    ServerFrame.Reply(
                                        id,
                                        HostReply.History(
                                            "session",
                                            HistoryReply.RecordText
                                                {
                                                    record = record
                                                    field = field
                                                    range_start = start
                                                    range_end = ending
                                                    total_bytes = length
                                                    complete = complete
                                                    text = text
                                                }
                                        )
                                    )
                                )
                            | _ -> failtest "unexpected request"

                        let connection, sent = scriptedPrint ignore handle
                        let output = PrintClient.RunOutput(PrintFormat.Json, writer)

                        let! result =
                            PrintClient.run (printOptions PrintFormat.Json) "prompt" output connection deadline.Token

                        output.Finish result
                        use parsed = JsonDocument.Parse(writer.ToString())
                        let json = parsed.RootElement
                        let complete = stage = "complete"
                        Expect.equal (text "status" json) (if complete then "ok" else "error") "outcome status"

                        Expect.equal
                            (text "text" json)
                            (if complete then first + chunk + tail else first)
                            "only complete committed text"

                        Expect.isFalse
                            (sent
                             |> Seq.exists (function
                                 | Request.Control _ -> true
                                 | _ -> false))
                            "settlement observed during output collection disarms cancellation"
                    }

            for stage in [ "suffix"; "divergent" ] do
                testCaseTask ("text reconciles the live stream with a " + stage + " commit")
                <| fun () ->
                    task {
                        use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                        use writer = new StringWriter()
                        let prefix = "streamed ✅"

                        let full =
                            if stage = "suffix" then
                                prefix + " plus notes"
                            else
                                "different reply"

                        let observe =
                            function
                            | ServerFrame.Event(HostEvent.Message {
                                                                      body = MessageContent.Assistant _
                                                                      id = "commit"
                                                                  }) ->
                                Expect.equal (writer.ToString()) prefix "text is written before the assistant commit"
                            | _ -> ()

                        let handle emit =
                            function
                            | Request.Message message ->
                                [
                                    ServerFrame.Reply(
                                        message.id,
                                        HostReply.Accepted(AdmissionKind.Message, "session", "input", 1L)
                                    )
                                    input
                                    delta prefix
                                    ServerFrame.Event(
                                        HostEvent.Delta("session", Some "input", true, "hidden reasoning")
                                    )
                                    committed "commit" full [ HistoryResponseFixtures.call "call" "probe" "{}" ]
                                    idle
                                    ServerFrame.Event(HostEvent.TurnFinished("session", "older"))
                                    committed "next" " next step" []
                                    ServerFrame.Event(HostEvent.TurnFinished("session", "older"))
                                    finished
                                    committed "other" "other client reply" []
                                ]
                                |> List.iter emit
                            | _ -> failtest "unexpected request"

                        let connection, _ = scriptedPrint observe handle
                        let output = PrintClient.RunOutput(PrintFormat.Text, writer)

                        let! result =
                            PrintClient.run (printOptions PrintFormat.Text) "prompt" output connection deadline.Token

                        output.Finish result

                        if stage = "suffix" then
                            Expect.isOk result "committed text extends the live prefix"

                            Expect.equal
                                (writer.ToString())
                                (full + " next step" + Environment.NewLine)
                                "write only the suffix and next commit"
                        else
                            Expect.isError result "divergence fails the turn"

                            Expect.equal
                                (writer.ToString())
                                (prefix + Environment.NewLine)
                                "the divergent commit is not emitted"
                    }

            testCaseTask "stream-json ends at its own receipt even when the next reply is available"
            <| fun () ->
                task {
                    use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                    use writer = new StringWriter()

                    let notifications =
                        [
                            input
                            delta "own reply"
                            idle
                            ServerFrame.Event(HostEvent.TurnFinished("other session", "input"))
                            ServerFrame.Event(HostEvent.TurnFinished("session", "previous"))
                            committed "own" "own reply" []
                            finished
                            committed "other" "other client reply" []
                        ]

                    let handle emit =
                        function
                        | Request.Message message ->
                            notifications |> List.iter emit

                            emit (
                                ServerFrame.Reply(
                                    message.id,
                                    HostReply.Accepted(AdmissionKind.Message, "session", "input", 1L)
                                )
                            )
                        | _ -> failtest "unexpected request"

                    let connection, _ = scriptedPrint ignore handle
                    let options = printOptions PrintFormat.StreamJson
                    let output = PrintClient.RunOutput(options.format, writer)
                    let! result = PrintClient.run options "prompt" output connection deadline.Token
                    Expect.isOk result "completed from the buffered notification"

                    let packets =
                        writer.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
                        |> Array.map parse

                    Expect.equal (TestJson.operation (Array.last packets)) "turn_finished" "explicit boundary"
                    Expect.equal (text "input" (Array.last packets)) "input" "matching receipt"
                    Expect.hasLength packets 6 "only this turn and its state"

                    Expect.isFalse
                        (writer.ToString().Contains("other client reply", StringComparison.Ordinal))
                        "no later reply"
                }
        ]

let private printCancelGatingTests =
    testList
        "print cancel gating/unit"
        [
            for stage in
                [
                    "admission timeout"
                    "pre-ACK overflow"
                    "interrupted before attachment"
                    "interrupted after attachment"
                    "closed after acknowledgment"
                    "finished before acknowledgment"
                ] do
                testCaseTask stage
                <| fun () ->
                    task {
                        use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 20.)
                        use interrupt = CancellationTokenSource.CreateLinkedTokenSource deadline.Token
                        use writer = new StringWriter()
                        let matching = stage = "interrupted after attachment"
                        let mutable readingAfterReceipt = false

                        let handle emit =
                            function
                            | Request.Message message ->

                                Expect.equal
                                    message.target
                                    (MessageTarget.Session "session")
                                    "existing Session is explicit"

                                Expect.equal
                                    message.admission
                                    (MessageAdmission.RequireIdle(
                                        Some
                                            {
                                                binding =
                                                    Some
                                                        { BindingRequest.empty with
                                                            model = Some "override"
                                                        }
                                                max_budget = Some 70L
                                            }
                                    ))
                                    "binding and budget ride with the prompt"

                                if stage = "pre-ACK overflow" then
                                    let payload = String('x', ClientLimits.maxObjectUtf8Bytes / 2)

                                    for _ in 1..17 do
                                        emit (ServerFrame.Event(HostEvent.Delta("session", None, false, payload)))

                                if stage = "finished before acknowledgment" then
                                    emit (ServerFrame.Event(HostEvent.TurnFinished("session", "input")))

                                if stage <> "admission timeout" then
                                    emit (
                                        ServerFrame.Reply(
                                            message.id,
                                            HostReply.Accepted(AdmissionKind.Message, "session", "input", 1L)
                                        )
                                    )

                                if stage = "closed after acknowledgment" then
                                    emit (
                                        ServerFrame.Event(
                                            HostEvent.Session
                                                { QueryResponseFixtures.snapshot "session" with
                                                    state = SessionRunState.Closed
                                                }
                                        )
                                    )

                                if stage.StartsWith("interrupted", StringComparison.Ordinal) then
                                    emit (
                                        ServerFrame.Event(
                                            HostEvent.Message(
                                                HistoryResponseFixtures.queuedUser "session" "input" 1L "prompt"
                                            )
                                        )
                                    )

                                    emit (
                                        ServerFrame.Event(
                                            HostEvent.Session
                                                { QueryResponseFixtures.snapshot "session" with
                                                    state = SessionRunState.Waiting
                                                }
                                        )
                                    )

                                    if matching then
                                        emit (
                                            ServerFrame.Event(
                                                HostEvent.Message(
                                                    HistoryResponseFixtures.user "session" "input" None 1L "prompt"
                                                )
                                            )
                                        )

                                    emit (ServerFrame.Event(HostEvent.Delta("session", None, true, "interrupt")))
                            | _ -> failtest "unexpected request"

                        let observe =
                            function
                            | ServerFrame.Event(HostEvent.Delta(_, _, true, "interrupt")) ->
                                readingAfterReceipt <- true
                                interrupt.Cancel()
                            | _ -> ()

                        let connection, sent = scriptedPrint observe handle

                        let options =
                            { printOptions PrintFormat.Json with
                                selection = SessionSelection.Resume "session"
                                binding =
                                    { BindingRequest.empty with
                                        model = Some "override"
                                    }
                                budget = Some 70L
                            }

                        let output = PrintClient.RunOutput(PrintFormat.Json, writer)

                        let run =
                            if stage = "admission timeout" then
                                PrintClient.runWithAdmissionTimeout (TimeSpan.FromMilliseconds 150.)
                            else
                                PrintClient.run

                        let! result = run options "prompt" output connection interrupt.Token

                        if stage = "finished before acknowledgment" then
                            Expect.isOk result "the buffered matching receipt finishes the turn"
                        else
                            Expect.isError result "the turn could not finish"

                        Expect.isFalse deadline.IsCancellationRequested "the test deadline did not interrupt the turn"

                        if stage = "admission timeout" then
                            Expect.equal
                                result
                                (Error "The host did not acknowledge the turn.")
                                "the admission deadline fired"

                        if stage.StartsWith("interrupted", StringComparison.Ordinal) then
                            Expect.isTrue readingAfterReceipt "the interrupt was delivered"

                        let controls =
                            sent
                            |> Seq.choose (function
                                | Request.Control(_, action) -> Some action
                                | _ -> None)
                            |> Seq.toList

                        Expect.equal
                            controls
                            (if
                                 stage = "pre-ACK overflow"
                                 || stage.StartsWith("interrupted", StringComparison.Ordinal)
                             then
                                 [ ControlRequest.Cancel("session", Some "input") ]
                             else
                                 [])
                            "an acknowledged receipt authorizes targeted cancellation until it finishes"
                    }
        ]

let private printProcessTests =
    testList
        "print CLI/e2e"
        [
            testCaseTask "print continue and resume refuse a Session already waiting or running"
            <| fun () ->
                withDirectory (fun root ->
                    task {
                        for busy in [ "waiting"; "running" ] do
                            let data = Path.Combine(root, busy)

                            let question =
                                {
                                    id = "pause"
                                    name = "ask_user"
                                    arguments = """{"question":"Original approval?"}"""
                                }

                            use provider =
                                new MockProviderServer(?toolCall = (if busy = "waiting" then Some question else None))

                            provider.Configure data
                            use host = start data root [ "host" ]

                            do!
                                Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            do! waitForHost host
                                            use client = new Client(data, root)

                                            let! _ =
                                                client.Message
                                                    "original"
                                                    "shared"
                                                    (if busy = "waiting" then "ask" else "hold-response")

                                            let! _ =
                                                client.Until(fun event ->
                                                    TestJson.operation event = "session.detail"
                                                    && text "state" (TestJson.payload event) = busy)

                                            if busy = "running" then
                                                do! provider.Entered.WaitAsync(TimeSpan.FromSeconds 5.)

                                            let! original =
                                                client.Detail "original-state" (SessionTarget.ofSelector "shared")

                                            for selection in [ [ "-c" ]; [ "-r"; "shared" ] ] do
                                                let! code, _, errors =
                                                    command
                                                        data
                                                        root
                                                        ([ "-p" ]
                                                         @ selection
                                                         @ [
                                                             "--model"
                                                             "changed"
                                                             "--max-budget"
                                                             "17"
                                                             "do not queue"
                                                         ])

                                                Expect.equal code 2 errors

                                                Expect.stringContains
                                                    errors
                                                    (if busy = "waiting" then
                                                         "Original approval?"
                                                     else
                                                         "Session is currently running")
                                                    "busy Session is explained"

                                            let! snapshot =
                                                client.Detail "current" (SessionTarget.ofSelector "shared")

                                            Expect.equal (text "state" snapshot) busy "the interactive turn is intact"

                                            Expect.equal
                                                (text "head" snapshot)
                                                (text "head" original)
                                                "no head change"

                                            Expect.equal
                                                (text "model" (snapshot.GetProperty "binding"))
                                                (text "model" (original.GetProperty "binding"))
                                                "no override"

                                            Expect.isFalse
                                                (snapshot.TryGetProperty("budget_limit") |> fst)
                                                "no budget override"

                                            use store = agentStore data
                                            let session = store.OpenRootSessions() |> List.exactlyOne

                                            Expect.isEmpty
                                                (store.Log session.id |> List.filter _.queued)
                                                "no orphaned input"
                                        })
                                    (fun () ->
                                        provider.Release()
                                        stopHost host)
                    })

            testCaseTask "print starts the shared host and supports text JSON NDJSON continue and resume"
            <| fun () ->
                withDirectory (fun root ->
                    task {
                        let data = Path.Combine(root, "data")
                        let other = Directory.CreateDirectory(Path.Combine(root, "other")).FullName
                        use provider = new MockProviderServer()
                        provider.Configure data

                        do!
                            Galatea.TestSupport.withAsyncCleanup
                                (fun () ->
                                    task {
                                        let! code, body, errors =
                                            commandWithInput data root [ "-p"; "question" ] "guide"

                                        Expect.equal code 0 errors

                                        Expect.equal
                                            body
                                            "Mock reply: guide\n\nquestion\n"
                                            "combined input and streamed text"

                                        let! code, body, errors =
                                            command
                                                data
                                                root
                                                [
                                                    "--print"
                                                    "--output-format"
                                                    "json"
                                                    "--max-budget"
                                                    "1000"
                                                    "remember"
                                                ]

                                        Expect.equal code 0 errors
                                        let json = parse body
                                        let id = text "session_id" json |> nonNull
                                        let selector = text "selector" json |> nonNull
                                        Expect.equal (text "status" json) "ok" body
                                        Expect.equal (text "text" json) "Mock reply: remember" "text occurs once"
                                        Expect.equal (json.GetProperty("tokens_charged").GetInt64()) 20L "root spend"

                                        let! code, _, errors = command data other [ "-p"; "other directory" ]
                                        Expect.equal code 0 errors

                                        let alias = Path.Combine(other, "root")
                                        Directory.CreateSymbolicLink(alias, root) |> ignore

                                        let! code, body, errors =
                                            command
                                                data
                                                other
                                                [
                                                    "-p"
                                                    "-c"
                                                    "--workdir"
                                                    alias
                                                    "--output-format"
                                                    "json"
                                                    "continue"
                                                ]

                                        Expect.equal code 0 errors

                                        Expect.equal
                                            (text "session_id" (parse body))
                                            id
                                            "newest matching canonical directory"

                                        Expect.equal
                                            ((parse body).GetProperty("tokens_charged").GetInt64())
                                            40L
                                            "same root spend"

                                        let! code, body, errors =
                                            commandWithInput
                                                data
                                                other
                                                [ "-p"; "--resume"; selector; "--output-format"; "stream-json" ]
                                                "resume stdin"

                                        Expect.equal code 0 errors

                                        let events =
                                            body.Split('\n', StringSplitOptions.RemoveEmptyEntries) |> Array.map parse

                                        let kinds = events |> Array.map (TestJson.operation)

                                        for kind in
                                            [ "session.message"; "session.delta"; "session.detail"; "turn_finished" ] do
                                            Expect.contains kinds kind "stream uses canonical notifications"

                                        Expect.equal
                                            (text "session" events[0])
                                            id
                                            "receipt names the explicitly resumed Session"

                                        let finished = Array.last events

                                        Expect.equal
                                            (TestJson.operation finished)
                                            "turn_finished"
                                            "last notification settles the turn"

                                        Expect.equal
                                            (text "input" finished)
                                            (text "input" events[0])
                                            "the receipt matches"

                                        let empty = Directory.CreateDirectory(Path.Combine(root, "empty")).FullName
                                        let! code, body, errors = command data empty [ "-p"; "--continue"; "missing" ]
                                        Expect.equal code 2 errors
                                        Expect.equal body "" "no blank Session or output"

                                        Expect.stringContains
                                            errors
                                            ("No open Session in " + empty + " to continue.")
                                            "explicit no-match diagnostic"

                                        let! code, _, errors = command data root [ "-p" ]
                                        Expect.equal code 2 errors
                                        Expect.stringContains errors "Provide a prompt" "blank prompt and EOF refused"
                                    })
                                (fun () ->
                                    task {
                                        let! code, _, errors = command data root [ "stop" ]
                                        Expect.equal code 0 errors
                                    })
                    })

            testCaseTask "print ends at its own receipt while another client queues work on the real Host"
            <| fun () ->
                withDirectory (fun root ->
                    task {
                        let data = Path.Combine(root, "data")
                        use provider = new MockProviderServer()
                        provider.Configure data
                        use host = start data root [ "host" ]

                        do!
                            Galatea.TestSupport.withAsyncCleanup
                                (fun () ->
                                    task {
                                        do! waitForHost host

                                        let printing =
                                            command
                                                data
                                                root
                                                [ "-p"; "--output-format"; "stream-json"; "hold-response" ]

                                        do! provider.Entered.WaitAsync(TimeSpan.FromSeconds 5.)
                                        use store = agentStore data
                                        let session = store.OpenRootSessions() |> List.exactlyOne
                                        let (SessionId sessionId) = session.id
                                        use other = new Client(data, root)

                                        other.Send(
                                            TestJson.objectValue
                                                [
                                                    "v", box (FrameCodec.version)
                                                    "type", box ("request")
                                                    "id", box ("subscribe")
                                                    "op", box ("session.subscribe")
                                                    "args",
                                                    box ((TestJson.objectValue [ "session_id", box (sessionId) ]))
                                                ]
                                        )

                                        let! _ = other.Until(hasId "subscribe")

                                        other.Send(
                                            TestJson.objectValue
                                                [
                                                    "v", box (FrameCodec.version)
                                                    "type", box ("request")
                                                    "id", box ("ordinary")
                                                    "op", box ("session.message")
                                                    "args",
                                                    box (
                                                        (TestJson.objectValue
                                                            [
                                                                "text", box ("other client's prompt")
                                                                "attachments", box ([]: string list)
                                                                "context_only", box (false)
                                                                "target",
                                                                box (
                                                                    (TestJson.objectValue
                                                                        [
                                                                            "kind", box ("session")
                                                                            "id", box (sessionId)
                                                                        ])
                                                                )
                                                            ])
                                                    )
                                                ]
                                        )

                                        let! queued = other.Until(hasId "ordinary")

                                        Expect.equal
                                            (TestJson.operation queued)
                                            "session.message"
                                            "ordinary input is queued"

                                        let inQueue =
                                            store.Log session.id
                                            |> List.exists (fun item ->
                                                item.queued
                                                && item.message.body =
                                                    MessageBody.Input(
                                                        Source.User,
                                                        [ Part.Text "other client's prompt" ]
                                                    ))

                                        Expect.isTrue inQueue "the ordinary input has not attached"
                                        Expect.equal provider.RequestCount 1 "only print has entered the model"
                                        provider.Release()
                                        let! code, body, errors = printing
                                        Expect.equal code 0 errors

                                        let events =
                                            body.Split('\n', StringSplitOptions.RemoveEmptyEntries) |> Array.map parse

                                        let receipt = text "input" events[0]
                                        let finished = Array.last events

                                        Expect.equal
                                            (TestJson.operation finished)
                                            "turn_finished"
                                            "printed event boundary"

                                        Expect.equal (text "input" finished) receipt "matching print receipt"

                                        let replies =
                                            events
                                            |> Array.filter (fun event -> TestJson.operation event = "session.delta")
                                            |> Array.map (text "text")

                                        Expect.sequenceEqual
                                            replies
                                            [ "Mock reply: hold-response" ]
                                            "only the print reply"

                                        let! _ =
                                            other.Until(fun event ->
                                                TestJson.operation event = "turn_finished"
                                                && text "input" event = receipt)

                                        let! later =
                                            other.Until(fun event -> TestJson.operation event = "session.delta")

                                        Expect.equal
                                            (text "text" later)
                                            "Mock reply: other client's prompt"
                                            "the queued client runs next"

                                        do!
                                            waitUntil "the other reply is durable" (fun () ->
                                                match store.Head session.id with
                                                | Some { body = MessageBody.Assistant turn } ->
                                                    turn.parts = [ Part.Text "Mock reply: other client's prompt" ]
                                                | _ -> false)
                                    })
                                (fun () ->
                                    provider.Release()
                                    stopHost host)
                    })

            testCaseTask "print falls back to committed text when the provider emits no deltas"
            <| fun () ->
                withDirectory (fun root ->
                    task {
                        let data = Path.Combine(root, "data")
                        use provider = new MockProviderServer(emitDeltas = false)
                        provider.Configure data
                        use host = start data root [ "host" ]

                        do!
                            Galatea.TestSupport.withAsyncCleanup
                                (fun () ->
                                    task {
                                        do! waitForHost host
                                        let prompt = "UTF-8 " + String.replicate 8000 "你好"
                                        let! code, body, errors = commandWithInput data root [ "--print" ] prompt
                                        Expect.equal code 0 errors

                                        Expect.equal
                                            body
                                            ("Mock reply: " + prompt + "\n")
                                            "reads the full committed text beyond its preview"
                                    })
                                (fun () -> stopHost host)
                    })

            testCaseTask "print cancels permissions and user questions before disconnecting"
            <| fun () ->
                withDirectory (fun root ->
                    task {
                        for name, args, blocked in
                            [
                                "ask_user", """{"question":"Continue processing?"}""", "Continue processing?"
                                "shell", """{"command":"printf blocked > outside","network":true}""", "Authorize shell"
                            ] do
                            let data = Path.Combine(root, name)
                            let work = Directory.CreateDirectory(Path.Combine(root, "work-" + name)).FullName

                            use provider =
                                new MockProviderServer(
                                    toolCall =
                                        {
                                            id = "pause"
                                            name = name
                                            arguments = args
                                        }
                                )

                            provider.Configure data
                            use host = start data work [ "host" ]

                            do!
                                Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            do! waitForHost host

                                            let! code, body, errors =
                                                command
                                                    data
                                                    work
                                                    [
                                                        "-p"
                                                        "--permission-mode"
                                                        "ask"
                                                        "--output-format"
                                                        "json"
                                                        "gate"
                                                    ]

                                            Expect.equal code 2 errors
                                            Expect.stringContains errors blocked "stderr identifies the prompt"
                                            let json = parse body
                                            Expect.equal (text "status" json) "error" body

                                            Expect.stringContains
                                                (text "error" json |> nonNull)
                                                blocked
                                                "JSON carries the blocked prompt"

                                            use client = new Client(data, work)

                                            client.SendRaw(
                                                ClientProtocol.encode (
                                                    Request.Sessions("settled-list", SessionsQuery.empty)
                                                )
                                            )

                                            let! listed = client.Until(hasId "settled-list")

                                            let entries =
                                                (TestJson.payload listed).GetProperty("items").GetProperty("entries")

                                            let settled = entries[0].GetProperty("summary")

                                            Expect.equal
                                                (text "state" settled)
                                                "idle"
                                                "the turn settles before disconnect"

                                            let! snapshot =
                                                client.Detail "settled" (text "session" settled |> nonNull)

                                            Expect.isFalse
                                                (snapshot.TryGetProperty("question") |> fst)
                                                "shared host has no orphan prompt"

                                            Expect.equal
                                                provider.RequestCount
                                                1
                                                "interruption never resumes model execution"

                                            Expect.isFalse
                                                (File.Exists(Path.Combine(work, "outside")))
                                                "approval did not run"
                                        })
                                    (fun () -> stopHost host)
                    })

            testCaseTask "SIGTERM cancels a live print turn and leaves the host available"
            <| fun () ->
                withDirectory (fun root ->
                    task {
                        let data = Path.Combine(root, "data")
                        use provider = new MockProviderServer()
                        provider.Configure data
                        use host = start data root [ "host" ]

                        do!
                            Galatea.TestSupport.withAsyncCleanup
                                (fun () ->
                                    task {
                                        do! waitForHost host
                                        use client = new Client(data, root)

                                        use child =
                                            start
                                                data
                                                root
                                                [ "-p"; "--output-format"; "stream-json"; "hold-response" ]

                                        child.StandardInput.Close()
                                        let errors = child.StandardError.ReadToEndAsync()

                                        let waitForState expected session =
                                            client.Until(fun event ->
                                                if TestJson.operation event = "session.updated" then
                                                    let summary = (TestJson.payload event).GetProperty "summary"

                                                    text "state" summary = expected
                                                    && text "session" summary = session
                                                else
                                                    false)

                                        do!
                                            Galatea.TestSupport.withAsyncCleanup
                                                (fun () ->
                                                    task {
                                                        do! provider.Entered.WaitAsync(TimeSpan.FromSeconds 10.)

                                                        use deadline =
                                                            new CancellationTokenSource(TimeSpan.FromSeconds 10.)

                                                        let! line = child.StandardOutput.ReadLineAsync deadline.Token

                                                        let session =
                                                            match
                                                                ClientProtocol.readFrame
                                                                    ClientLimits.maxObjectUtf8Bytes
                                                                    (nonNull line)
                                                            with
                                                            | Ok(ServerFrame.Reply(_,
                                                                                   HostReply.Accepted(_,
                                                                                                      session,
                                                                                                      _,
                                                                                                      _))) -> session
                                                            | other ->
                                                                failtestf "Expected the print receipt, got %O" other

                                                        let! _ = waitForState "running" session

                                                        Expect.equal
                                                            (kill (child.Id, 15))
                                                            0
                                                            "signal sent to the print client"

                                                        do! Galatea.TestSupport.TestWait.Exit child
                                                        let! errors = errors
                                                        Expect.equal child.ExitCode 2 errors

                                                        Expect.stringContains
                                                            errors
                                                            "interrupted"
                                                            "signal diagnostic"

                                                        let! _ = waitForState "idle" session

                                                        Expect.isFalse host.HasExited "shared host stays up"
                                                    })
                                                (fun () ->
                                                    provider.Release()
                                                    stopHost child)
                                    })
                                (fun () -> stopHost host)
                    })
        ]

let private suspendedRetirementTest =
    testCaseTask "host shutdown releases retired MCP mounts held by a suspended permission turn"
    <| fun () ->
        withDirectory (fun root ->
            task {
                let data = Path.Combine(root, "data")
                let pidFile = Path.Combine(root, "retired.pid")
                let childPidFile = Path.Combine(root, "retired-child.pid")
                let script = Path.Combine(root, "mcp.sh")
                File.WriteAllText(script, mcpFixtureScript)

                use provider =
                    new MockProviderServer(
                        toolCall =
                            {
                                id = "pending"
                                name = "mcp__fixture__hold"
                                arguments = "{}"
                            }
                    )

                Directory.CreateDirectory data |> ignore
                let configPath = Config.configurationPath data

                File.WriteAllText(
                    configPath,
                    TestJson.text (
                        TestJson.objectValue
                            [
                                "providers", box (provider.Providers)
                                "model", box (provider.ModelConfig)
                                "permissions", box ((TestJson.objectValue [ "mode", box ("ask") ]))
                                "mcp",
                                box (
                                    [
                                        (TestJson.objectValue
                                            [
                                                "prefix", box ("fixture")
                                                "command", box ("/bin/sh")
                                                "args",
                                                box (
                                                    [
                                                        script
                                                        pidFile
                                                        "tool"
                                                        childPidFile
                                                        Path.Combine(root, "release")
                                                    ]
                                                )
                                                "required", box (true)
                                            ])
                                    ]
                                )
                            ]
                    )
                )

                use host = start data root [ "host" ]

                do!
                    Galatea.TestSupport.withAsyncCleanup
                        (fun () ->
                            task {
                                do! waitForHost host
                                use client = new Client(data, root)
                                let! _ = client.Message "prompt" "shared" "Start the MCP tool"

                                let! _ =
                                    client.Until(fun event ->
                                        TestJson.operation event = "session.detail"
                                        && text "state" (TestJson.payload event) = "waiting")

                                let pid = File.ReadAllText pidFile |> Int32.Parse
                                let childPid = File.ReadAllText childPidFile |> Int32.Parse
                                Expect.isFalse (File.Exists(pidFile + ".calling")) "the tool waits for permission"

                                let saved = Json.Nodes.JsonNode.Parse(File.ReadAllText configPath) |> nonNull
                                saved["mcp"] <- Json.Nodes.JsonArray()
                                File.WriteAllText(configPath, saved.ToJsonString())

                                client.Send(
                                    JsonElement.Parse(
                                        ClientProtocol.encode (Request.Settings("retire", SettingsRequest.Reload))
                                    )
                                )

                                let! reply = client.Until(hasId "retire")
                                Expect.equal (TestJson.operation reply) "settings" (reply.GetRawText())

                                Expect.isTrue
                                    (alive pid && alive childPid)
                                    "the suspended turn holds the retired mount"

                                Expect.equal (kill (host.Id, 15)) 0 "request host shutdown"
                                let! exited = Galatea.TestSupport.TestWait.ForExit(host, 4000)
                                Expect.isTrue exited "shutdown completes before the retirement timeout"
                                Expect.equal host.ExitCode 0 "shutdown succeeds"

                                do!
                                    waitUntil "the retired MCP process group was reaped" (fun () ->
                                        not (alive pid || alive childPid))
                            })
                        (fun () -> stopHost host)
            })

let private forcedRetirementTest =
    testCaseTask "ToolSet closes retired MCP processes at shutdown even if their drain never completes"
    <| fun () ->
        withDirectory (fun root ->
            task {
                let pidFile = Path.Combine(root, "retired.pid")
                let childPidFile = Path.Combine(root, "retired-child.pid")
                let script = Path.Combine(root, "mcp.sh")
                File.WriteAllText(script, mcpFixtureScript)

                let sandbox = Sandbox.requireLinux Some root |> Result.defaultWith failtest

                let mount =
                    {
                        prefix = "fixture"
                        required = true
                        discoveryTimeout = TimeSpan.FromSeconds 3.
                        callTimeout = TimeSpan.FromSeconds 30.
                        transport =
                            McpMountTransport.Stdio(
                                1024 * 1024,
                                "/bin/sh",
                                [ script; pidFile; "tool"; childPidFile; Path.Combine(root, "release") ],
                                Set.empty
                            )
                    }

                let options =
                    {
                        directory = root
                        shell = sandbox
                        allowUnsandboxed = fun () -> true
                        shellEnvironment = fun _ -> Set.empty, Set.empty
                        hooks = fun () -> HooksConfiguration.empty
                        mcpEnvironment = ExecutionEnvironment.keepEnvironment Set.empty
                        fileRead = Composition.readFile
                        webRedirectDecision = fun _ _ -> Decision.Ask
                        prepareImage = fun _ -> failtest "The fixture has no images."
                        mcp = [ mount ]
                        providerName =
                            Config.ModelBindings().Read
                            >> Result.toOption
                            >> Option.flatten
                            >> Option.map _.provider
                        profileNames = fun () -> Ok []
                    }

                let! created = ToolSet.create options CancellationToken.None
                use tools = created |> Result.defaultWith failtest
                let pid = File.ReadAllText pidFile |> Int32.Parse
                let childPid = File.ReadAllText childPidFile |> Int32.Parse

                let context =
                    {
                        isChild = false
                        session = SessionId "fixture"
                        turn = MessageId "turn"
                        settings =
                            {
                                providerProfile = None
                                instructions = None
                                model = "fixture"
                                effort = None
                                workspace = Galatea.Agent.Workspace.Dir(root, Galatea.Agent.WorkspaceAccess.ReadWrite)
                                profile = None
                                rawPrompt = false
                                tools = Set.empty
                                mode = PermissionMode.Bypass
                            }
                        directory = Some root
                        sessionDirectory = root
                        worktreeReads = fun _ -> Task.FromResult(Ok(None, []))
                        reviewedPath = None
                        commitObservation = fun commit -> commit ()
                        yieldTurn = ignore
                        write = ignore
                        save = fun _ _ -> failtest "The fixture has no files."
                    }

                let adapter =
                    (tools.snapshot ()).adapters
                    |> List.find (fun tool -> tool.spec.name = "mcp__fixture__hold")

                let running = adapter.run context "{}" CancellationToken.None

                let blocked =
                    TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                use store = Store.Open(Path.Combine(root, "store"))

                use host =
                    Host.Start(
                        store,
                        { HostConfig.defaults store (fun _ -> failtest "no model") [] with
                            toolSnapshot = tools.snapshot
                        }
                    )

                let taskId = TaskId "fixture"
                host.Runtime.TrackAdapterTask(taskId, (adapter.spec, blocked.Task))

                try
                    do! waitUntil "retiring MCP call starts" (fun () -> File.Exists(pidFile + ".calling"))

                    let! result = tools.reload host [] CancellationToken.None

                    Expect.isOk result "the mount is retired"
                    Expect.isTrue (alive pid && alive childPid) "retirement waits before shutdown"
                    do! (tools.close ()).WaitAsync(TimeSpan.FromSeconds 9.)
                    Expect.isFalse blocked.Task.IsCompleted "the original drain remains blocked"

                    do!
                        waitUntil "shutdown force-closes the process group" (fun () ->
                            not (alive pid || alive childPid))

                    let! finished = running.WaitAsync(TimeSpan.FromSeconds 1.)

                    match finished.outcome with
                    | Outcome.Failed _ -> ()
                    | outcome -> failtestf "Expected the forced close to end the call, got %O." outcome
                finally
                    blocked.TrySetResult() |> ignore
                    host.Runtime.FinishAdapterTask taskId
            })

let private reloadProcessTests =
    testList
        "live tools/e2e"
        [
            testCaseTask "MCP changes reuse, replace and drain mounts while Skills refresh open root Sessions"
            <| fun () ->
                withDirectory (fun root ->
                    task {
                        let data = Path.Combine(root, "data")
                        let oldPid = Path.Combine(root, "old.pid")
                        let replacementPid = Path.Combine(root, "replacement.pid")
                        let provisionalPid = Path.Combine(root, "provisional.pid")
                        let badPid = Path.Combine(root, "bad.pid")
                        let release = Path.Combine(root, "release")
                        let server = Path.Combine(root, "mcp.sh")
                        File.WriteAllText(server, mcpFixtureScript)

                        let mount prefix pid mode =
                            (TestJson.objectValue
                                [
                                    "prefix", box (prefix)
                                    "command", box ("/bin/sh")
                                    "args", box ([ server; pid; mode; ""; release ])
                                    "required", box (true)
                                ])

                        let original = mount "fixture" oldPid "tool"
                        let replacement = mount "fixture" replacementPid "replacement"
                        let oldTool = "mcp__fixture__hold"
                        let newTool = "mcp__fixture__updated"

                        use provider =
                            new MockProviderServer(
                                toolCall =
                                    {
                                        id = "mcp-call"
                                        name = oldTool
                                        arguments = "{}"
                                    }
                            )

                        provider.Configure data
                        use host = start data root [ "host" ]

                        do!
                            Galatea.TestSupport.withAsyncCleanup
                                (fun () ->
                                    task {
                                        do! waitForHost host
                                        use client = new Client(data, root)

                                        let settings id operation =
                                            task {
                                                client.Send(
                                                    TestJson.objectValue
                                                        [
                                                            "v", box (FrameCodec.version)
                                                            "type", box ("request")
                                                            "id", box (id)
                                                            "op", box ("settings")
                                                            "args",
                                                            box ((TestJson.objectValue [ "kind", box (operation) ]))
                                                        ]
                                                )

                                                return! client.Until(hasId id)
                                            }

                                        let items (event: JsonElement) =
                                            Expect.equal (TestJson.operation event) "settings" (event.GetRawText())
                                            (TestJson.payload event).GetProperty("items")

                                        let update id version (mounts: JsonElement list) =
                                            task {
                                                let section =
                                                    TestJson.objectValue
                                                        [ "kind", box "mcp"; "mcp_mount_dto", box mounts ]

                                                client.SendRaw(
                                                    sprintf
                                                        """{"v":%d,"type":"request","op":"settings","id":%s,"args":{"kind":"update","expected_version":%s,"sections":[%s]}}"""
                                                        FrameCodec.version
                                                        (TestJson.text id)
                                                        (TestJson.text version)
                                                        (section.GetRawText())
                                                )

                                                let! reply = client.Until(hasId id)
                                                return items reply
                                            }

                                        let initialize selector (selected: string list option) =
                                            task {
                                                let payload =
                                                    TestJson.node (
                                                        (TestJson.objectValue
                                                            [
                                                                "v", box (FrameCodec.version)
                                                                "type", box ("request")
                                                                "id", box (selector)
                                                                "op", box ("session.message")
                                                                "args",
                                                                box (
                                                                    (TestJson.objectValue
                                                                        [
                                                                            "text", box ("setup")
                                                                            "context_only", box (true)
                                                                            "attachments", box ([]: string list)
                                                                            "target",
                                                                            box (
                                                                                (TestJson.objectValue
                                                                                    [
                                                                                        "kind", box ("selector")
                                                                                        "selector", box (selector)
                                                                                        "setup",
                                                                                        box (
                                                                                            (TestJson.objectValue
                                                                                                [
                                                                                                    "workdir",
                                                                                                    box (root)
                                                                                                ])
                                                                                        )
                                                                                    ])
                                                                            )
                                                                        ])
                                                                )
                                                            ])
                                                    )
                                                    |> nonNull

                                                selected
                                                |> Option.iter (fun tools ->
                                                    (((nonNull payload["args"]).AsObject()["target"] |> nonNull)
                                                        .AsObject()["setup"]
                                                     |> nonNull)
                                                        .AsObject()["tools"] <- TestJson.node tools)

                                                client.SendRaw(payload.ToJsonString())
                                                let! reply = client.Until(hasId selector)

                                                Expect.equal
                                                    (TestJson.operation reply)
                                                    "session.message"
                                                    (reply.GetRawText())
                                            }

                                        let selectedTools id =
                                            task {
                                                let! sessions = client.Sessions id

                                                let details = ResizeArray<JsonElement>()

                                                for session in sessions do
                                                    let target = text "session" session |> nonNull
                                                    let! detail = client.Detail (id + target) target
                                                    details.Add detail

                                                let sessions = List.ofSeq details

                                                return
                                                    sessions
                                                    |> List.map (fun snapshot ->
                                                        let names =
                                                            snapshot
                                                                .GetProperty("binding")
                                                                .GetProperty("tools")
                                                                .EnumerateArray()
                                                            |> Seq.map (fun value -> value.GetString() |> nonNull)
                                                            |> Set.ofSeq

                                                        text "selector" snapshot, names)
                                                    |> Map.ofList
                                            }

                                        let skillDescription id =
                                            task {
                                                client.SendRaw(
                                                    ClientProtocol.encode (
                                                        Request.Settings(
                                                            id,
                                                            SettingsRequest.Capabilities(
                                                                CapabilityQuery.create
                                                                    {
                                                                        session_id =
                                                                            Some(SessionTarget.ofSelector "default")
                                                                        profile = None
                                                                        query = "skill"
                                                                        page_size = 30
                                                                        cursor = None
                                                                    }
                                                                |> Result.defaultWith failtest
                                                            )
                                                        )
                                                    )
                                                )

                                                let! result = client.Until(hasId id)

                                                Expect.equal
                                                    (TestJson.operation result)
                                                    "settings.capabilities"
                                                    (result.GetRawText())

                                                let skill =
                                                    (TestJson.payload result)
                                                        .GetProperty("items")
                                                        .GetProperty("entries")
                                                        .EnumerateArray()
                                                    |> Seq.filter (fun entry -> text "name" entry = "skill")
                                                    |> Seq.exactlyOne

                                                return text "description" skill |> nonNull
                                            }

                                        do! initialize "default" None
                                        do! initialize "limited" (Some [ "read" ])
                                        do! initialize "chat" (Some [])
                                        let! initial = settings "initial" "get"
                                        let version event = text "version" event

                                        let! added = update "add-mcp" (version (items initial)) [ original ]

                                        Expect.isFalse
                                            (added.GetProperty("restart_required").GetBoolean())
                                            "mount applied on save"

                                        let mounted = File.ReadAllText oldPid |> Int32.Parse
                                        let! unchanged = settings "unchanged" "reload"
                                        let unchanged = items unchanged

                                        Expect.equal
                                            (File.ReadAllText oldPid |> Int32.Parse)
                                            mounted
                                            "unchanged mount keeps its process"

                                        Expect.isFalse
                                            (unchanged.GetProperty("restart_required").GetBoolean())
                                            "reload reports active configuration"

                                        let! rejected =
                                            update
                                                "fail-mcp"
                                                (version unchanged)
                                                [
                                                    original
                                                    mount "provisional" provisionalPid "tool"
                                                    mount "required" badPid "bad"
                                                ]

                                        Expect.isTrue
                                            (rejected.GetProperty("restart_required").GetBoolean())
                                            "failed required mount leaves saved edits pending"

                                        Expect.stringContains
                                            (rejected.GetProperty("notices").GetRawText())
                                            "Required MCP required"
                                            "failure is returned in the settings reply"

                                        Expect.isTrue (alive mounted) "first mount stayed running"
                                        let provisional = File.ReadAllText provisionalPid |> Int32.Parse

                                        do!
                                            waitUntil "provisional MCP mount closes after rollback" (fun () ->
                                                not (alive provisional))

                                        let! previous = selectedTools "after-failure"

                                        Expect.isTrue
                                            (previous["default"].Contains oldTool)
                                            "failed reload preserves prior tools"

                                        let! restored = update "restore-mcp" (version rejected) [ original ]

                                        Expect.isFalse
                                            (restored.GetProperty("restart_required").GetBoolean())
                                            "successful reload clears the flag"

                                        use printing =
                                            start data root [ "-p"; "--permission-mode"; "bypass"; "hold-response" ]

                                        printing.StandardInput.Close()
                                        let output = printing.StandardOutput.ReadToEndAsync()
                                        let errors = printing.StandardError.ReadToEndAsync()

                                        do!
                                            Galatea.TestSupport.withAsyncCleanup
                                                (fun () ->
                                                    task {
                                                        do! provider.Entered.WaitAsync(TimeSpan.FromSeconds 10.)
                                                        let skills = Path.Combine(data, "skills")

                                                        Directory.CreateSymbolicLink(
                                                            skills,
                                                            Path.Combine(root, "missing")
                                                        )
                                                        |> ignore

                                                        let! invalid = settings "invalid-skills" "reload"

                                                        Expect.equal
                                                            (TestJson.operation invalid)
                                                            "error"
                                                            "a linked Skills directory refuses reload"

                                                        Expect.isTrue
                                                            (alive mounted)
                                                            "invalid Skills kept the old catalog"

                                                        File.Delete skills

                                                        let skill =
                                                            Directory
                                                                .CreateDirectory(Path.Combine(skills, "example"))
                                                                .FullName

                                                        File.WriteAllText(
                                                            Path.Combine(skill, "SKILL.md"),
                                                            "---\nname: example\ndescription: Example skill\n---\nLocal instructions"
                                                        )

                                                        let! skillResult = settings "add-skill" "reload"
                                                        items skillResult |> ignore
                                                        let! description = skillDescription "catalog-added"

                                                        Expect.stringContains
                                                            description
                                                            "example: Example skill"
                                                            "reload publishes the new Skill"

                                                        let! selected = selectedTools "skill-selection"

                                                        Expect.isTrue
                                                            (selected["default"].Contains "skill")
                                                            "the default root keeps the Skill tool"

                                                        Expect.equal
                                                            selected["limited"]
                                                            (set [ "read" ])
                                                            "restricted root persists"

                                                        Expect.isEmpty selected["chat"] "chat-only root persists"

                                                        let path = Config.configurationPath data

                                                        let saved =
                                                            Json.Nodes.JsonNode.Parse(File.ReadAllText(path))
                                                            |> nonNull

                                                        saved["mcp"] <- TestJson.node [ replacement ]

                                                        File.WriteAllText(path, saved.ToJsonString())
                                                        let! replaced = settings "replace-mcp" "reload"
                                                        let replaced = items replaced

                                                        Expect.isFalse
                                                            (replaced.GetProperty("restart_required").GetBoolean())
                                                            "the replacement is active"

                                                        Expect.isTrue
                                                            (alive mounted)
                                                            "the streaming model step retains its old adapter"

                                                        let replacedPid =
                                                            File.ReadAllText replacementPid |> Int32.Parse

                                                        Expect.notEqual
                                                            replacedPid
                                                            mounted
                                                            "only the modified server reconnects"

                                                        let! selected = selectedTools "replacement-selection"

                                                        Expect.isTrue
                                                            (selected["default"].Contains newTool)
                                                            "default root receives the replacement"

                                                        Expect.isFalse
                                                            (selected["default"].Contains oldTool)
                                                            "old name is removed"

                                                        provider.Release()

                                                        do!
                                                            waitUntil "retired MCP tool starts" (fun () ->
                                                                File.Exists(oldPid + ".calling"))

                                                        Expect.isTrue
                                                            (alive mounted)
                                                            "retired mount drains its active call"

                                                        let! removed = update "remove-mcp" (version replaced) []

                                                        Expect.isFalse
                                                            (removed.GetProperty("restart_required").GetBoolean())
                                                            "removal is applied live"

                                                        do!
                                                            waitUntil "replacement MCP exits" (fun () ->
                                                                not (alive replacedPid))

                                                        Expect.isTrue
                                                            (alive mounted)
                                                            "another reload does not truncate the older call"

                                                        File.WriteAllText(release, "")
                                                        do! Galatea.TestSupport.TestWait.Exit printing
                                                        let! errors = errors
                                                        let! output = output
                                                        Expect.equal printing.ExitCode 0 errors

                                                        Expect.stringContains
                                                            output
                                                            "Mock reply:"
                                                            "the model completes after the retired call settles"

                                                        do!
                                                            waitUntil "old MCP drains and exits" (fun () ->
                                                                not (alive mounted))

                                                        use store = agentStore data

                                                        let active =
                                                            store.OpenRootSessions()
                                                            |> List.find (fun session ->
                                                                session.settings.mode = PermissionMode.Bypass)

                                                        let history =
                                                            store.Path active.id
                                                            |> List.map (fun message ->
                                                                Transcript.formatBody message.body)
                                                            |> String.concat "\n"

                                                        Expect.stringContains
                                                            history
                                                            "old mount completed"
                                                            "the retired MCP call completed without transport interruption"

                                                        File.Delete(Path.Combine(skill, "SKILL.md"))
                                                        let! rescanned = settings "remove-skill" "reload"
                                                        items rescanned |> ignore
                                                        let! description = skillDescription "catalog-removed"

                                                        Expect.isFalse
                                                            (description.Contains("example: Example skill"))
                                                            "reload removes retired Skill metadata"

                                                        Expect.stringContains
                                                            description
                                                            "galatea-guide:"
                                                            "the guide stays discoverable"

                                                        let! selected = selectedTools "skill-removed"

                                                        Expect.isTrue
                                                            (selected["default"].Contains "skill")
                                                            "the built-in guide remains available after removing the last user Skill"
                                                    })
                                                (fun () ->
                                                    File.WriteAllText(release, "")
                                                    stopHost printing)
                                    })
                                (fun () -> stopHost host)
                    })
            suspendedRetirementTest
            forcedRetirementTest
        ]

let private guideTest =
    testCaseTask "model loads the offline guide with the active host and Session configuration" (fun () ->
        withDirectory (fun root ->
            task {
                let data = Path.Combine(root, "data")

                use provider =
                    new MockProviderServer(
                        toolCall =
                            {
                                id = "guide-call"
                                name = "skill"
                                arguments = """{"name":"galatea-guide"}"""
                            }
                    )

                let skill = Directory.CreateDirectory(Path.Combine(data, "skills", "review"))

                File.WriteAllText(
                    Path.Combine(skill.FullName, "SKILL.md"),
                    "---\nname: review\ndescription: Private description\n---\nprivate-skill-body"
                )

                let profiles = Directory.CreateDirectory(Path.Combine(data, "profiles"))

                File.WriteAllText(
                    Path.Combine(profiles.FullName, "reader.md"),
                    "---\nname: reader\n---\nprivate-profile-body"
                )

                let server = Path.Combine(root, "mcp.sh")
                File.WriteAllText(server, mcpFixtureScript)

                File.WriteAllText(
                    Config.configurationPath data,
                    TestJson.text (
                        TestJson.objectValue
                            [
                                "providers", box (provider.Providers)
                                "model", box (provider.ModelConfig)
                                "mcp",
                                box (
                                    [
                                        (TestJson.objectValue
                                            [
                                                "prefix", box ("sample")
                                                "command", box ("/bin/sh")
                                                "args",
                                                box (
                                                    [
                                                        server
                                                        Path.Combine(root, "pid")
                                                        "tool"
                                                        ""
                                                        "private-mount-arg"
                                                    ]
                                                )
                                                "required", box (true)
                                            ])
                                    ]
                                )
                            ]
                    )
                )

                use host = start data root [ "host" ]

                do!
                    Galatea.TestSupport.withAsyncCleanup
                        (fun () ->
                            task {
                                do! waitForHost host

                                let! code, _, errors =
                                    command
                                        data
                                        root
                                        [ "-p"; "--permission-mode"; "bypass"; "Describe this Session" ]

                                Expect.equal code 0 errors
                                use store = agentStore data
                                let session = store.OpenRootSessions() |> List.exactlyOne

                                let guide =
                                    store.Path session.id
                                    |> List.pick (fun message ->
                                        match message.body with
                                        | MessageBody.Result("guide-call",
                                                             TaskReply.Finished(Outcome.Returned [ Part.Text guide ])) ->
                                            Some guide
                                        | _ -> None)

                                for expected in
                                    [
                                        "# Galatea guide"
                                        "Working directory: " + root
                                        "Model: mock-model"
                                        "Provider profile: mock"
                                        "Permission mode: Bypass"
                                        "Enabled tools: " + String.concat ", " session.settings.tools
                                        "Mounted MCP servers: sample"
                                        "Installed user Skills: review"
                                        "Available Profiles: reader"
                                    ] do
                                    Expect.stringContains
                                        guide
                                        expected
                                        "the guide uses the current binding and mounted catalog"

                                for privateValue in
                                    [
                                        "GALATEA_FIXTURE_KEY"
                                        "local-fixture"
                                        provider.Endpoint
                                        "private-mount-arg"
                                        "private-profile-body"
                                        "private-skill-body"
                                    ] do
                                    Expect.isFalse
                                        (guide.Contains(privateValue, StringComparison.Ordinal))
                                        "only public names reach the guide"
                            })
                        (fun () -> stopHost host)
            }))

let private debugRequestTests =
    testList
        "debug request"
        [
            testList
                "unit"
                [
                    testCase "CLI accepts only a Session and optional trailing JSON flag"
                    <| fun () ->
                        let parse args =
                            CliArgs.debugRequest (Array.ofList ("debug" :: "request" :: args))

                        Expect.equal (parse [ "stored" ]) (Ok("stored", false)) "text default"
                        Expect.equal (parse [ "stored"; "--json" ]) (Ok("stored", true)) "JSON flag"

                        for invalid in
                            [
                                []
                                [ "--json" ]
                                [ "stored"; "extra" ]
                                [ "stored"; "--other" ]
                                [ "stored"; "--json"; "--json" ]
                            ] do
                            Expect.isError (parse invalid) "invalid invocation"
                ]

            testList
                "integration"
                [
                    testCaseTask "absent host leaves the application directory untouched"
                    <| fun () ->
                        withDirectory (fun root ->
                            task {
                                let data = Path.Combine(root, "data")

                                let! code, output, error =
                                    command data root [ "debug"; "request"; "stored"; "--json" ]

                                Expect.equal code 2 "host unavailable"
                                Expect.isEmpty output "no preview"
                                Expect.stringContains error "No background host is running" "actionable diagnostic"
                                Expect.isFalse (Directory.Exists data) "read-only command never starts a host"
                            })

                    testCaseTask "socket CLI redacts instructions, MCP metadata and conversation bodies across pages"
                    <| fun () ->
                        withDirectory (fun root ->
                            task {
                                let data = Path.Combine(root, "data")
                                Galatea.App.Common.AgentDirectory.initialize data
                                let secret = "seeded-secret-do-not-print"
                                File.WriteAllText(Path.Combine(root, "AGENTS.md"), secret + "-workspace")
                                let script = Path.Combine(root, "mcp.sh")

                                File.WriteAllText(
                                    script,
                                    mcpFixtureScript.Replace("Held call", secret + "-description")
                                )

                                File.WriteAllText(
                                    Config.configurationPath data,
                                    TestJson.text (
                                        TestJson.objectValue
                                            [
                                                "mcp",
                                                box (
                                                    [
                                                        (TestJson.objectValue
                                                            [
                                                                "prefix", box ("private")
                                                                "command", box ("/bin/sh")
                                                                "args",
                                                                box ([ script; Path.Combine(root, "pid"); "tool" ])
                                                                "required", box (true)
                                                            ])
                                                    ]
                                                )
                                            ]
                                    )
                                )

                                let current =
                                    use store = agentStore data

                                    let settings =
                                        {
                                            providerProfile = None
                                            instructions = Some(secret + "-session")
                                            model = "fixture"
                                            effort = None
                                            mode = PermissionMode.Ask
                                            workspace =
                                                Galatea.Agent.Workspace.Dir(
                                                    root,
                                                    Galatea.Agent.WorkspaceAccess.ReadWrite
                                                )
                                            profile = None
                                            rawPrompt = false
                                            tools = set [ "read"; "mcp__private__hold" ]
                                        }

                                    let now = DateTimeOffset.UtcNow

                                    let s =
                                        store.CreateSession(
                                            settings,
                                            SessionLineage.Root(Some "stored"),
                                            None,
                                            now,
                                            id = Selectors.session "stored"
                                        )
                                        |> Result.defaultWith failtest

                                    let folder = store.SessionDirectory s.id
                                    Directory.CreateDirectory folder |> ignore
                                    let file = secret + "-image.png"
                                    File.WriteAllBytes(Path.Combine(folder, file), [| 1uy; 2uy; 3uy |])

                                    store.Append(
                                        s.id,
                                        MessageBody.Input(Source.User, [ Part.Image(FileRef file, "image/png") ]),
                                        now
                                    )
                                    |> ignore

                                    for _ in 1..64 do
                                        store.Append(
                                            s.id,
                                            MessageBody.Input(Source.User, [ Part.Text(secret + "-text") ]),
                                            now
                                        )
                                        |> ignore

                                    let append read =
                                        let turn =
                                            {
                                                model = "fixture"
                                                parts = [ Part.Text secret ]
                                                native = Some secret
                                                reasoning = Some secret
                                                calls = []
                                                stop = StopReason.Natural
                                                usage =
                                                    {
                                                        input = 8000L
                                                        output = 1L
                                                        cacheRead = read
                                                        cacheWrite = 128L
                                                    }
                                            }

                                        store.Append(s.id, MessageBody.Assistant turn, now) |> ignore

                                    append 0L
                                    append 6000L
                                    s

                                use host = start data root [ "host" ]

                                do!
                                    Galatea.TestSupport.withAsyncCleanup
                                        (fun () ->
                                            task {
                                                do! waitForHost host

                                                for json in [ false; true ] do
                                                    let args =
                                                        [ "debug"; "request"; "stored" ]
                                                        @ (if json then [ "--json" ] else [])

                                                    let! code, output, error = command data root args
                                                    Expect.equal code 0 error

                                                    Expect.isFalse
                                                        ((output + error).Contains secret)
                                                        "all secret-bearing sources stay on host"

                                                    Expect.isFalse
                                                        (output.Contains "mcp__private__hold")
                                                        "external name is redacted"

                                                    Expect.stringContains output "[redacted]" "redaction is explicit"

                                                    Expect.stringContains
                                                        output
                                                        "same-model provider switches"
                                                        "interpretation boundary"

                                                    if json then
                                                        let preview =
                                                            (TestJson.decode ProtocolCodecs.requestPreviewSnapshot) (
                                                                parse output
                                                            )
                                                            |> Result.defaultWith failtest

                                                        let head = preview.preview_at_current_head

                                                        Expect.equal
                                                            head.session
                                                            (BackendProjection.sessionText current.id)
                                                            "stored Session"

                                                        Expect.isFalse
                                                            head.prefix_frozen
                                                            "read-only CLI never freezes the prefix"

                                                        Expect.hasLength preview.messages 67 "all pages"

                                                        Expect.equal
                                                            (preview.messages.Head.image_parts,
                                                             preview.messages.Head.media_bytes)
                                                            (1, Some 3L)
                                                            "media length without decoding image bytes"

                                                        Expect.hasLength preview.cache_turns 2 "both turns"

                                                        Expect.equal
                                                            head.cache_audit.latest_hit_rate
                                                            (Some 0.75)
                                                            "latest hit fraction"

                                                        Expect.equal
                                                            head.cache_audit.estimated_prior_input_shortfall
                                                            2000L
                                                            "notable shortfall"

                                                        let mcp =
                                                            preview.tools
                                                            |> List.find (fun t -> t.label = "[redacted]")

                                                        let fingerprint =
                                                            Galatea.App.Common.Utf8.encode (secret + "-description")
                                                            |> Galatea.App.Common.ContentDigest.compute
                                                            |> Galatea.App.Common.ContentDigest.toText

                                                        Expect.equal
                                                            mcp.description.sha256
                                                            fingerprint
                                                            "fingerprint of actual offered MCP description"

                                                        Expect.equal
                                                            (List.map _.label preview.tools)
                                                            [ "[redacted]"; "read" ]
                                                            "ordinal order before redaction"
                                                    else
                                                        Expect.stringContains
                                                            output
                                                            "Request preview at current head"
                                                            "preview scope"

                                                        Expect.stringContains
                                                            output
                                                            "latest hit 75%"
                                                            "human-readable audit"
                                            })
                                        (fun () -> stopHost host)
                            })
                ]
        ]

let tests =
    testList
        "host processes"
        [
            debugRequestTests
            helperProcessTests
            cliTests
            testList "print admission/unit" [ printAdmissionTests ]
            printOutputTests
            printCancelGatingTests
            printProcessTests
            reloadProcessTests
            testList
                "integration"
                [
                    guideTest
                    testCaseTask "worktree CLI lists every page and exits two after a Git removal failure"
                    <| fun () ->
                        withDirectory (fun root ->
                            task {
                                let data = Path.Combine(root, "data")
                                use _host = stopBackgroundHostOnExit data root
                                let repo = Directory.CreateDirectory(Path.Combine(root, "repo")).FullName
                                Galatea.GitFixture.run repo [ "init"; "-q" ]

                                Galatea.GitFixture.run
                                    repo
                                    [
                                        "-c"
                                        "user.name=Fixture"
                                        "-c"
                                        "user.email=test@example.invalid"
                                        "commit"
                                        "--allow-empty"
                                        "-qm"
                                        "base"
                                    ]

                                let ids = [ for i in 1..55 -> $"historical-%02d{i}" ]

                                Galatea.App.Common.AgentDirectory.initialize data

                                let! locked, winnerId =
                                    task {
                                        use store = Store.Open(Config.storeDirectory data)

                                        let! wt =
                                            WorktreeHost.acquireWorktree
                                                data
                                                store
                                                store.ReserveWorktree
                                                repo
                                                CancellationToken.None

                                        let wt = wt |> Result.defaultWith failtest
                                        let now = DateTimeOffset.UtcNow
                                        store.SealWorktree(wt.id, Some "reviewed", now) |> Result.defaultWith failtest
                                        Galatea.GitFixture.run repo [ "worktree"; "lock"; wt.path ]

                                        for id in ids do
                                            let row =
                                                { wt with
                                                    id = id
                                                    path = Path.Combine(Path.GetDirectoryName(wt.path) |> nonNull, id)
                                                }

                                            store.ReserveWorktree(row, now) |> Result.defaultWith failtest

                                            store.BeginWorktreeReclaim(id, now)
                                            |> Result.defaultWith failtest
                                            |> ignore

                                            store.MarkWorktreeReclaimed(id, now) |> Result.defaultWith failtest

                                        let! winner =
                                            WorktreeHost.acquireWorktree
                                                data
                                                store
                                                store.ReserveWorktree
                                                repo
                                                CancellationToken.None

                                        let winner = winner |> Result.defaultWith failtest
                                        File.WriteAllText(Path.Combine(winner.path, "accepted"), "candidate")

                                        store.SealWorktree(winner.id, Some "accepted", now)
                                        |> Result.defaultWith failtest

                                        return wt.id, winner.id
                                    }

                                let! code, output, errors = command data root [ "worktrees"; "list"; "--json" ]
                                Expect.equal code 0 errors

                                let listed =
                                    (parse output).GetProperty("worktrees").EnumerateArray()
                                    |> Seq.map (text "id")
                                    |> Seq.toList

                                Expect.equal
                                    (List.sort listed)
                                    (List.sort (winnerId :: locked :: ids))
                                    "single JSON document includes every page"

                                let! code, output, errors = command data repo [ "worktrees"; "apply"; winnerId ]
                                Expect.equal code 0 errors

                                Expect.stringContains
                                    output
                                    ("Applied worktree " + winnerId + " to " + repo + ".")
                                    "default target"

                                Expect.stringContains output "1 file changed" "stat printed"

                                Expect.stringContains
                                    output
                                    ("galatea worktrees prune --id " + winnerId)
                                    "reclaim instructions"

                                File.Delete(Path.Combine(repo, "accepted"))

                                let! code, output, errors =
                                    command
                                        data
                                        root
                                        [ "worktrees"; "apply"; winnerId; "--workdir"; repo; "--reclaim"; "--json" ]

                                Expect.equal code 0 errors
                                let applied = parse output
                                Expect.equal (text "target_dir" applied) repo "normalized target"

                                Expect.equal
                                    (text "state" (applied.GetProperty("worktree")))
                                    "reclaimed"
                                    "reclaimed snapshot"

                                Expect.equal
                                    (File.ReadAllText(Path.Combine(repo, "accepted")))
                                    "candidate"
                                    "real CLI apply"

                                let! code, output, errors = command data root [ "worktrees"; "prune" ]
                                Expect.equal code 2 "failed Git removal sets process status"
                                Expect.stringContains output "Reclaimed 0 worktree(s)" "summary printed"
                                Expect.stringContains errors locked "failed ID printed"
                                Expect.stringContains errors "locked" "Git error printed"
                            })
                    testCaseTask "mock provider serves consecutive POSTs on one connection"
                    <| fun () ->
                        task {
                            use provider = new MockProviderServer()
                            let mutable connections = 0
                            use handler = new Net.Http.SocketsHttpHandler(UseProxy = false)

                            handler.PlaintextStreamFilter <-
                                fun context _ ->
                                    Interlocked.Increment(&connections) |> ignore
                                    ValueTask.FromResult context.PlaintextStream

                            use http = new Net.Http.HttpClient(handler)

                            http.DefaultRequestHeaders.Authorization <-
                                Net.Http.Headers.AuthenticationHeaderValue("Bearer", "local-fixture")

                            for _ in 1..2 do
                                use body = new Net.Http.StringContent("""{"input":[]}""")
                                use! response = http.PostAsync(provider.Endpoint + "responses", body)
                                response.EnsureSuccessStatusCode() |> ignore
                                let! reply = response.Content.ReadAsStringAsync()
                                Expect.stringContains reply "response.completed" "the complete SSE response is readable"

                            Expect.equal connections 1 "both requests reuse the socket"
                            Expect.equal provider.RequestCount 2 "the server received both requests"
                        }

                    testCaseTask "CLI guidance help does not initialize application data"
                    <| fun () ->
                        task {
                            do!
                                withDirectory (fun root ->
                                    task {
                                        let data = Path.Combine(root, "not-created")

                                        for arguments in
                                            [ [ "--help" ]; [ "-h" ]; [ "help" ]; [ "auth" ]; [ "auth"; "--help" ] ] do
                                            let! code, output, errors = command data root arguments
                                            Expect.equal code 0 errors

                                            Expect.stringContains
                                                output
                                                "GALATEA_HOME"
                                                "help explains the configuration boundary"

                                            Expect.stringContains
                                                output
                                                "consent"
                                                "authentication actions are discoverable"

                                            if List.head arguments <> "auth" then
                                                Expect.stringContains
                                                    output
                                                    "type /config"
                                                    "help names the terminal configuration command"

                                                Expect.stringContains
                                                    output
                                                    "The background host exits once all clients leave and running work drains."
                                                    "help describes when the background host exits"

                                            Expect.isFalse
                                                (Directory.Exists data)
                                                "help creates no configuration or store"

                                        return ()
                                    })

                        }

                    testCaseTask "subcommand help and invalid flags do not start a host or touch the store"
                    <| fun () ->
                        withDirectory (fun root ->
                            task {
                                let data = Path.Combine(root, "not-created")

                                for name in [ "attach"; "stop"; "backup"; "restore" ] do
                                    for flag in [ "--help"; "-h" ] do
                                        let! code, output, errors = command data root [ name; flag ]
                                        Expect.equal code 0 (name + " help succeeds")

                                        Expect.stringContains
                                            output
                                            ("galatea " + name + " ")
                                            "help describes the command"

                                        Expect.isEmpty errors "help writes to stdout"

                                for name, flags in
                                    [
                                        "attach", [ "-c" ]
                                        "attach", [ "-r"; "main" ]
                                        "stop", [ "--unknown" ]
                                        "backup", [ "--unknown" ]
                                        "restore", [ "--unknown" ]
                                    ] do
                                    let! code, output, errors = command data root (name :: flags)
                                    Expect.equal code 2 (name + " rejects invalid flags")
                                    Expect.isEmpty output "usage errors write to stderr"

                                    Expect.stringContains
                                        errors
                                        ("Usage: galatea " + name)
                                        "usage belongs to the command"

                                Expect.isFalse (Directory.Exists data) "commands leave application data untouched"

                                Expect.isEmpty
                                    (Directory.EnumerateFileSystemEntries root)
                                    "commands leave the workdir untouched"
                            })

                    testCaseTask "CLI guidance identifies configuration failures before starting a host"
                    <| fun () ->
                        task {
                            do!
                                withDirectory (fun root ->
                                    task {
                                        let config = Path.Combine(root, "config.json")
                                        let invalid = "{invalid configuration"
                                        File.WriteAllText(config, invalid)

                                        for arguments in [ [ "host" ]; [ "auth"; "status" ] ] do
                                            let! code, output, errors = command root root arguments
                                            Expect.equal code 2 "invalid configuration refuses startup"
                                            Expect.isEmpty output "errors do not enter machine-readable output"

                                            Expect.stringContains
                                                errors
                                                config
                                                "error identifies the selected configuration"

                                            Expect.stringContains errors "Fix this file" "error explains recovery"

                                            Expect.isFalse (Fixtures.hasSharedHost root) "no ready host is published"

                                        return
                                            Expect.equal
                                                (File.ReadAllText config)
                                                invalid
                                                "diagnostics do not replace broken configuration"
                                    })

                        }

                    testCaseTask "redirected interactive launches fail before starting a host"
                    <| fun () ->
                        withDirectory (fun root ->
                            task {
                                let data = Path.Combine(root, "not-created")

                                for arguments in
                                    [ []; [ "attach" ]; [ "attach"; "saved" ]; [ "-c" ]; [ "-r"; "saved" ] ] do
                                    let! code, output, errors = commandWithInput data root arguments "prompt"
                                    Expect.equal code 2 "a terminal is required"
                                    Expect.isEmpty output "the diagnostic is on stderr"

                                    Expect.stringContains
                                        errors
                                        "Use galatea -p for non-interactive runs."
                                        "print guidance"

                                    Expect.isFalse (Directory.Exists data) "a refused launch does not initialize data"
                            })

                    testCaseTask "a foreground host is refused before store creation when the supervisor lock is held"
                    <| fun () ->
                        withDirectory (fun root ->
                            task {
                                use _claim = BackendDiscovery.claimSupervisor root |> Result.defaultWith failtest
                                let! code, output, errors = command root root [ "host" ]
                                Expect.equal code 2 "second host refused"
                                Expect.stringContains errors BackendDiscovery.supervisorBusy "lock refusal"
                                Expect.isEmpty output "refused launch starts no client"
                                Expect.isFalse (Directory.Exists(Config.storeDirectory root)) "store was never opened"
                            })

                    testCaseTask "the launching client reports errors before background detachment"
                    <| fun () ->
                        withDirectory (fun root ->
                            task {
                                let claim = BackendDiscovery.claimSupervisor root |> Result.defaultWith failtest
                                claim.Dispose()
                                let log = BackendDiscovery.supervisorLog root
                                Directory.CreateDirectory log |> ignore

                                let! code, output, errors = command root root [ "list" ]
                                Expect.equal code 2 "failure to open the supervisor log prevents startup"
                                Expect.isEmpty output "startup diagnostics go to stderr"
                                Expect.stringContains errors log "the launch reports the child's startup failure"
                            })

                    testCaseTask "a detached Linux host redirects its native standard descriptors"
                    <| fun () ->
                        task {
                            if OperatingSystem.IsLinux() then
                                do!
                                    withDirectory (fun root ->
                                        task {
                                            use child = start root root [ "host"; "--background" ]
                                            child.StandardInput.Close()

                                            return!
                                                Galatea.TestSupport.withAsyncCleanup
                                                    (fun () ->
                                                        task {
                                                            do!
                                                                waitUntil "background host ready" (fun () ->
                                                                    File.Exists(Fixtures.sharedSocketPath root))

                                                            use! _connection =
                                                                Fixtures.connectSocket
                                                                    (Fixtures.sharedSocketPath root)
                                                                    CancellationToken.None

                                                            let descriptor fd =
                                                                FileInfo($"/proc/%d{child.Id}/fd/%d{fd}").LinkTarget

                                                            let log = BackendDiscovery.supervisorLog root

                                                            Expect.equal
                                                                (descriptor 0)
                                                                "/dev/null"
                                                                "native stdin reaches EOF"

                                                            Expect.equal
                                                                (descriptor 1)
                                                                log
                                                                "native stdout survives the launcher"

                                                            Expect.equal
                                                                (descriptor 2)
                                                                log
                                                                "native stderr survives the launcher"
                                                        })
                                                    (fun () -> stopHost child)
                                        })
                        }

                    testCaseTask "CLI guidance preserves explicit registration selection and does not expose tokens"
                    <| fun () ->
                        task {
                            do!
                                withDirectory (fun root ->
                                    task {
                                        let selected = Path.Combine(root, "selected account.json")
                                        let defaultPath = Path.Combine(root, "chatgpt", "default.json")

                                        let tokens: ChatGptOAuth.Tokens =
                                            {
                                                accessToken = "fixture-secret-access"
                                                refreshToken = Some "fixture-secret-refresh"
                                                idToken = "fixture-secret-id"
                                                expiresAt = DateTimeOffset.UtcNow.AddHours 1.
                                                scopes = [ ChatGptOAuth.permission ]
                                            }

                                        let registration: ChatGptOAuth.Registration =
                                            {
                                                clientId = "oaiapp_fixture"
                                                subject = "fixture-subject"
                                                email = None
                                                tokens = Some tokens
                                            }

                                        ChatGptCredentials.write defaultPath registration
                                        |> Result.defaultWith (fst >> _.message >> failtest)

                                        let original = File.ReadAllBytes defaultPath

                                        for credentials, state, nextAction in
                                            [
                                                None, "Signed out", "login"
                                                Some { tokens with scopes = [] }, "permission is missing", "consent"
                                                Some
                                                    { tokens with
                                                        expiresAt = DateTimeOffset.UtcNow.AddHours -1.
                                                        refreshToken = None
                                                    },
                                                "expired",
                                                "login"
                                            ] do
                                            ChatGptCredentials.write
                                                selected
                                                { registration with
                                                    tokens = credentials
                                                }
                                            |> Result.defaultWith (fst >> _.message >> failtest)

                                            let! code, output, errors =
                                                command root root [ "auth"; "status"; selected ]

                                            Expect.equal code 0 errors

                                            Expect.stringContains
                                                output
                                                state
                                                "status distinguishes the credential state"

                                            Expect.stringContains
                                                output
                                                ("galatea auth " + nextAction)
                                                "status provides the correct next action"

                                            Expect.stringContains
                                                output
                                                selected
                                                "follow-up keeps the selected registration"

                                            Expect.stringContains
                                                errors
                                                selected
                                                "command identifies the selected registration"

                                            Expect.isFalse
                                                ((output + errors).Contains "fixture-secret"
                                                 || (output + errors).Contains registration.clientId)
                                                "credentials stay out of diagnostics"

                                        return
                                            Expect.sequenceEqual
                                                (File.ReadAllBytes defaultPath)
                                                original
                                                "another registration is untouched"
                                    })

                        }

                    testCaseTask "CLI status reads a refresh marker without taking the credential lock"
                    <| fun () ->
                        withDirectory (fun root ->
                            task {
                                let path = Path.Combine(root, "account.json")
                                let marker = path + ".refreshing"

                                let tokens: ChatGptOAuth.Tokens =
                                    {
                                        accessToken = "fixture-access"
                                        refreshToken = Some "fixture-refresh"
                                        idToken = "fixture-id"
                                        expiresAt = DateTimeOffset.UtcNow.AddHours -1.
                                        scopes = [ ChatGptOAuth.permission ]
                                    }

                                let registration: ChatGptOAuth.Registration =
                                    {
                                        clientId = "oaiapp_fixture"
                                        subject = "fixture-subject"
                                        email = None
                                        tokens = Some tokens
                                    }

                                ChatGptCredentials.write path registration
                                |> Result.defaultWith (fst >> _.message >> failtest)

                                let before = File.ReadAllBytes path

                                do!
                                    task {
                                        let! acquired = ChatGptCredentials.tryAcquire path CancellationToken.None
                                        use _held = acquired |> Result.defaultWith (fst >> _.message >> failtest)

                                        ChatGptCredentials.writeText marker "Refresh in progress."
                                        |> Result.defaultWith (fst >> _.message >> failtest)

                                        let! code, text, errors =
                                            (command root root [ "auth"; "status"; path ])
                                                .WaitAsync(TimeSpan.FromSeconds 5.)

                                        Expect.equal code 0 errors

                                        Expect.stringContains
                                            text
                                            "refresh is in progress or did not finish"
                                            "read-only refresh status"

                                        Expect.isFalse
                                            (text.Contains "galatea auth login")
                                            "status cannot diagnose abandonment under an active lock"

                                        Expect.sequenceEqual (File.ReadAllBytes path) before "credentials unchanged"
                                        Expect.isTrue (File.Exists marker) "refresh marker unchanged"
                                    }

                                let source =
                                    (ChatGptAuth.createSource path
                                     |> Result.defaultWith (fst >> _.message >> failtest))
                                        .Value

                                match! source.authorize CancellationToken.None with
                                | Error(error, _) ->
                                    Expect.stringContains
                                        error.message
                                        "galatea auth login"
                                        "authorization diagnoses an abandoned refresh under the lock"
                                | Ok _ -> failtest "An abandoned credential refresh cannot authorize."

                                ChatGptCredentials.write
                                    path
                                    { registration with
                                        email = Some "refreshed@example.test"
                                        tokens =
                                            Some
                                                { tokens with
                                                    expiresAt = DateTimeOffset.UtcNow.AddHours 1.
                                                }
                                    }
                                |> Result.defaultWith (fst >> _.message >> failtest)

                                File.Delete marker
                                let! code, text, errors = command root root [ "auth"; "status"; path ]
                                Expect.equal code 0 errors
                                Expect.stringContains text "refreshed@example.test" "read committed registration"
                                Expect.stringContains text "ready locally" "refresh completed"
                            })

                    testCaseTask "CLI guidance formats authentication failures without exception internals"
                    <| fun () ->
                        task {
                            do!
                                withDirectory (fun root ->
                                    task {
                                        let missing = Path.Combine(root, "missing-account.json")
                                        let! code, output, errors = command root root [ "auth"; "models"; missing ]
                                        Expect.equal code 2 "missing credentials fail without a provider request"
                                        Expect.isEmpty output "failed discovery emits no model rows"
                                        Expect.stringContains errors missing "failure identifies the registration"
                                        Expect.stringContains errors "galatea auth login" "failure explains recovery"

                                        Expect.isFalse
                                            (errors.Contains "kind =")
                                            "structured errors are rendered for users"

                                        return
                                            Expect.isFalse
                                                (errors.Contains "NotStarted")
                                                "execution evidence is not a CLI instruction"
                                    })

                        }

                    testCaseTask "MCP setup failure and cancellation close all started mount processes"
                    <| fun () ->
                        task {
                            if not (OperatingSystem.IsLinux()) then
                                skiptest "Linux process regression"

                            for mode in [ "bad"; "wait" ] do
                                do!
                                    withDirectory (fun root ->
                                        task {
                                            let data = Path.Combine(root, "data")
                                            Directory.CreateDirectory data |> ignore
                                            let fixture = Path.Combine(root, "mcp.sh")
                                            File.WriteAllText(fixture, mcpFixtureScript)

                                            let owners =
                                                [ Path.Combine(root, "first.pid"); Path.Combine(root, "second.pid") ]

                                            let mounts =
                                                List.zip [ "first", "good"; "second", mode ] owners
                                                |> List.map (fun ((prefix, mode), pid) ->
                                                    (TestJson.objectValue
                                                        [
                                                            "prefix", box (prefix)
                                                            "required", box (true)
                                                            "command", box ("/bin/sh")
                                                            "args", box ([ fixture; pid; mode; pid + ".child" ])
                                                        ]))

                                            File.WriteAllText(
                                                Path.Combine(data, "config.json"),
                                                TestJson.text

                                                    (TestJson.objectValue [ "mcp", box (mounts) ])
                                            )

                                            use host = start data root [ "host" ]
                                            let errors = host.StandardError.ReadToEndAsync()
                                            let output = host.StandardOutput.ReadToEndAsync()
                                            let identities = ResizeArray<int * int64>()

                                            do!
                                                (Galatea.TestSupport.withAsyncCleanup
                                                    (fun () ->
                                                        task {
                                                            for owner in
                                                                (owners
                                                                 |> List.collect (fun path ->
                                                                     [ path; path + ".child" ])) do
                                                                do!
                                                                    waitUntil "MCP process startup" (fun () ->
                                                                        (File.Exists owner
                                                                         && File.ReadAllText(owner).Trim().Length > 0)
                                                                        || host.HasExited)


                                                                Expect.isTrue
                                                                    (File.Exists owner)
                                                                    (errors.IsCompleted
                                                                     |> fun doneReading ->
                                                                         if doneReading then
                                                                             errors.Result
                                                                         else
                                                                             "MCP PID was not written")

                                                                let pid = Int32.Parse(File.ReadAllText(owner).Trim())

                                                                Expect.isGreaterThan
                                                                    pid
                                                                    1
                                                                    "fixture process identity is positive"

                                                                Expect.notEqual
                                                                    pid
                                                                    host.Id
                                                                    "the fixture cannot name its host"

                                                                Expect.notEqual
                                                                    pid
                                                                    Environment.ProcessId
                                                                    "the fixture cannot name the test runner"

                                                                if alive pid then
                                                                    try
                                                                        use child = Process.GetProcessById pid

                                                                        identities.Add(
                                                                            pid,
                                                                            child.StartTime.ToUniversalTime().Ticks
                                                                        )
                                                                    with :? ArgumentException ->
                                                                        ()

                                                            if mode = "wait" then
                                                                do! stopHost host
                                                            else
                                                                let! awaited13 =
                                                                    Galatea.TestSupport.TestWait.ForExit(host, 10000)

                                                                Expect.isTrue (awaited13) "failed startup exits"

                                                            let! error = errors

                                                            Expect.equal
                                                                host.ExitCode
                                                                (if mode = "wait" then 0 else 2)
                                                                error

                                                            if mode = "bad" then
                                                                Expect.stringContains
                                                                    error
                                                                    "protocol version"
                                                                    "the setup failure survives cleanup"

                                                            for owner in
                                                                (owners
                                                                 |> List.collect (fun path ->
                                                                     [ path; path + ".child" ])) do
                                                                let pid = Int32.Parse(File.ReadAllText(owner).Trim())

                                                                do!
                                                                    waitUntil
                                                                        "every started mount process exits"
                                                                        (fun () -> not (alive pid))

                                                            Expect.isFalse
                                                                (Fixtures.hasSharedHost data)
                                                                "failed or cancelled setup never publishes a host"

                                                            let! _ = output
                                                            return ()
                                                        })
                                                    (fun () ->
                                                        task {
                                                            if not host.HasExited then
                                                                host.Kill(true)
                                                                do! Galatea.TestSupport.TestWait.Exit(host)

                                                            for pid, started in identities do
                                                                try
                                                                    use child = Process.GetProcessById pid

                                                                    if
                                                                        not child.HasExited
                                                                        && child.StartTime.ToUniversalTime().Ticks =
                                                                            started
                                                                    then
                                                                        child.Kill(true)

                                                                        let! awaited15 =
                                                                            Galatea.TestSupport.TestWait.ForExit(
                                                                                child,
                                                                                2000
                                                                            )

                                                                        awaited15 |> ignore
                                                                with :? ArgumentException ->
                                                                    ()

                                                            return ()
                                                        }))
                                        })

                        }
                    testCaseTask "optional MCP setup failure leaves local Sessions available"
                    <| fun () ->
                        task {
                            if not (OperatingSystem.IsLinux()) then
                                skiptest "Linux process regression"

                            do!
                                withDirectory (fun root ->
                                    task {
                                        let data = Path.Combine(root, "data")
                                        Directory.CreateDirectory data |> ignore
                                        let fixture = Path.Combine(root, "optional-mcp.sh")
                                        let owner = Path.Combine(root, "optional.pid")
                                        File.WriteAllText(fixture, mcpFixtureScript)
                                        use provider = new MockProviderServer()

                                        File.WriteAllText(
                                            Path.Combine(data, "config.json"),
                                            TestJson.text

                                                (
                                                    TestJson.objectValue
                                                        [
                                                            "providers", box (provider.Providers)
                                                            "model", box (provider.ModelConfig)
                                                            "mcp",
                                                            box (
                                                                [
                                                                    (TestJson.objectValue
                                                                        [
                                                                            "prefix", box ("offline")
                                                                            "required", box (false)
                                                                            "command", box ("/bin/sh")
                                                                            "args",
                                                                            box (
                                                                                [
                                                                                    fixture
                                                                                    owner
                                                                                    "bad"
                                                                                    owner + ".child"
                                                                                ]
                                                                            )
                                                                        ])
                                                                ]
                                                            )
                                                        ]
                                                )
                                        )

                                        use host = start data root [ "host" ]
                                        let errors = host.StandardError.ReadToEndAsync()
                                        let output = host.StandardOutput.ReadToEndAsync()

                                        do!
                                            (Galatea.TestSupport.withAsyncCleanup
                                                (fun () ->
                                                    task {
                                                        do!
                                                            waitUntil
                                                                "optional failure does not prevent startup"
                                                                (fun () ->
                                                                    Fixtures.hasSharedHost data || host.HasExited)


                                                        let! awaited30 =
                                                            task {
                                                                if host.HasExited then
                                                                    return! errors
                                                                else
                                                                    return "host remains available"
                                                            }

                                                        Expect.isFalse host.HasExited (awaited30)
                                                        use client = new Client(data, root)

                                                        client.Send(
                                                            JsonElement.Parse(
                                                                ClientProtocol.encode (
                                                                    Request.Subscribe("sub-main", Some "main")
                                                                )
                                                            )
                                                        )

                                                        let! ack = client.Until(hasId "sub-main")

                                                        Expect.equal
                                                            (TestJson.operation ack)
                                                            "session.subscribe"
                                                            (ack.GetRawText())

                                                        let! receipt =
                                                            client.Message
                                                                "local-after-optional-failure"
                                                                "main"
                                                                "hello"

                                                        let session = text "session" receipt

                                                        let! awaited32 =
                                                            client.Until(fun event ->
                                                                Galatea.Tui.ClientJson.assistantReply event
                                                                |> Option.exists (fun (owner, reply) ->
                                                                    Some owner = Option.ofObj session
                                                                    && reply = "Mock reply: hello"))

                                                        awaited32 |> ignore

                                                        Expect.equal
                                                            provider.RequestCount
                                                            1
                                                            "the local provider answered once"

                                                        client.Close()

                                                        Expect.isFalse
                                                            host.HasExited
                                                            "shared host survives client exit"

                                                        do! stopHost host
                                                        let! awaited34 = errors
                                                        Expect.equal host.ExitCode 0 (awaited34)
                                                        let! _ = output
                                                        return ()
                                                    })
                                                (fun () ->
                                                    task {
                                                        if not host.HasExited then
                                                            return! stopHost host
                                                    }))
                                    })

                        }
                    testCaseTask "an orderly host shutdown stops the MCP server and its child"
                    <| fun () ->
                        if not (OperatingSystem.IsLinux()) then
                            skiptest "Linux process observation"

                        withDirectory (fun root ->
                            task {
                                let data = Path.Combine(root, "data")
                                Directory.CreateDirectory data |> ignore
                                let script = Path.Combine(root, "mcp.sh")
                                File.WriteAllText(script, mcpFixtureScript)
                                let serverPid = Path.Combine(root, "server.pid")
                                let childPid = Path.Combine(root, "child.pid")

                                File.WriteAllText(
                                    Path.Combine(data, "config.json"),
                                    TestJson.text (
                                        TestJson.objectValue
                                            [
                                                "mcp",
                                                box (
                                                    [
                                                        (TestJson.objectValue
                                                            [
                                                                "prefix", box ("fixture")
                                                                "command", box ("/bin/sh")
                                                                "args", box ([ script; serverPid; "busy"; childPid ])
                                                            ])
                                                    ]
                                                )
                                            ]
                                    )
                                )

                                use host = start data root [ "host" ]
                                let errors = host.StandardError.ReadToEndAsync()
                                let output = host.StandardOutput.ReadToEndAsync()

                                do!
                                    Galatea.TestSupport.withAsyncCleanup
                                        (fun () ->
                                            task {
                                                do!
                                                    waitUntil "shared host starts" (fun () ->
                                                        Fixtures.hasSharedHost data || host.HasExited)

                                                if host.HasExited then
                                                    let! diagnostics = errors
                                                    failtestf "The host exited before it became ready: %s" diagnostics

                                                let pids =
                                                    [ serverPid; childPid ]
                                                    |> List.map (File.ReadAllText >> Int32.Parse)

                                                Expect.isTrue (List.forall alive pids) "the MCP processes are running"
                                                do! stopHost host
                                                let! diagnostics = errors
                                                Expect.equal host.ExitCode 0 diagnostics

                                                do!
                                                    waitUntil "MCP processes terminate" (fun () ->
                                                        pids |> List.forall (alive >> not))

                                                let! _ = output
                                                return ()
                                            })
                                        (fun () -> stopHost host)
                            })
                    testCaseTask "a disabled host shell call cannot start hooks or write its sentinel"
                    <| fun () ->
                        withDirectory (fun root ->
                            task {
                                let data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName
                                let work = Directory.CreateDirectory(Path.Combine(root, "work")).FullName

                                use provider =
                                    new MockProviderServer(
                                        toolCall =
                                            {
                                                id = "stale-host-call"
                                                name = "shell"
                                                arguments =
                                                    """{"command":"touch command-ran","unsandboxed":true,"description":"exercise the disposable fixture"}"""
                                            }
                                    )

                                provider.Configure data
                                let path = Config.configurationPath data
                                let document = Json.Nodes.JsonNode.Parse(File.ReadAllText path) |> nonNull

                                document["permissions"] <-
                                    TestJson.node (
                                        TestJson.objectValue
                                            [ "mode", box ("bypass"); "allow_unsandboxed", box (false) ]
                                    )

                                document["hooks"] <-
                                    TestJson.node (
                                        JsonElement.Parse
                                            """{"pre_tool_use":[{"matcher":"shell","command":"touch pre-ran"}],"post_tool_use":[{"matcher":"shell","command":"touch post-ran"}]}"""
                                    )

                                File.WriteAllText(path, document.ToJsonString())
                                use host = start data work [ "host" ]

                                do!
                                    Galatea.TestSupport.withAsyncCleanup
                                        (fun () ->
                                            task {
                                                do! waitForHost host
                                                use client = new Client(data, work)
                                                let! receipt = client.Message "launch" "main" "exercise shell policy"

                                                do!
                                                    waitUntil
                                                        "the provider receives the denied tool result"
                                                        (fun () -> provider.RequestCount >= 2)

                                                use store = agentStore data

                                                let state =
                                                    store.Tasks(SessionId(nonNull (text "session" receipt)))
                                                    |> List.exactlyOne

                                                match state.state with
                                                | TaskState.Done(Outcome.Denied _) -> ()
                                                | other -> failtestf "expected refusal before launch, got %O" other

                                                for name in [ "pre-ran"; "command-ran"; "post-ran" ] do
                                                    Expect.isFalse (File.Exists(Path.Combine(work, name))) name
                                            })
                                        (fun () -> stopHost host)
                            })
                    testCaseTask "sandboxed commands survive socket detach and stop on host signal or death"
                    <| fun () ->
                        task {
                            if not (OperatingSystem.IsLinux()) then
                                skiptest "Linux PID namespace lifecycle"

                            for ending in [ "signal"; "killed" ] do
                                do!
                                    withDirectory (fun root ->
                                        task {
                                            let data = Path.Combine(root, "data")
                                            let work = Path.Combine(root, "work")
                                            Directory.CreateDirectory work |> ignore
                                            let marker = Path.Combine(work, "command.ready")
                                            let held = Path.Combine(work, "command.lock")

                                            let command =
                                                "exec flock -F command.lock /bin/sh -c 'touch command.ready; exec sleep 60'"

                                            use provider = new MockProviderServer(command)
                                            provider.Configure data
                                            use host = start data work [ "host" ]
                                            let output = host.StandardOutput.ReadToEndAsync()
                                            let errors = host.StandardError.ReadToEndAsync()

                                            do!
                                                Galatea.TestSupport.withAsyncCleanup
                                                    (fun () ->
                                                        task {
                                                            do!
                                                                waitUntil "host listens" (fun () ->
                                                                    Fixtures.hasSharedHost data || host.HasExited)

                                                            use client = new Client(data, work)
                                                            let! receipt = client.Message "launch" "main" "run-shell"

                                                            try
                                                                do!
                                                                    waitUntil "shell starts" (fun () ->
                                                                        File.Exists marker)
                                                            with :? AssertException as failure ->
                                                                use store = agentStore data

                                                                let session =
                                                                    SessionId(nonNull (text "session" receipt))

                                                                let tasks = store.Tasks session |> List.map _.state
                                                                let transcript = store.Path session |> List.map _.body

                                                                failtestf
                                                                    "%s (%s, %d provider requests). Tasks: %O. Transcript: %O"
                                                                    failure.Message
                                                                    ending
                                                                    provider.RequestCount
                                                                    tasks
                                                                    transcript

                                                            Expect.isTrue
                                                                (File.Exists marker)
                                                                "the command starts in the sandbox"

                                                            Expect.isFalse
                                                                (Fixtures.lockReleased held)
                                                                "the command holds the file lock"

                                                            do!
                                                                waitUntil "model observed shell handle" (fun () ->
                                                                    provider.RequestCount >= 2)

                                                            client.Close()

                                                            Expect.isFalse
                                                                (Fixtures.lockReleased held)
                                                                "client detach leaves work running"

                                                            if ending = "signal" then
                                                                kill (host.Id, 15) |> ignore
                                                            else
                                                                host.Kill()

                                                            let! exited =
                                                                Galatea.TestSupport.TestWait.ForExit(host, 10000)

                                                            Expect.isTrue exited "host exits within its cleanup wait"

                                                            if ending <> "killed" then
                                                                let! diagnostics = errors
                                                                Expect.equal host.ExitCode 0 diagnostics

                                                            do!
                                                                waitUntil
                                                                    "sandboxed command releases its lock"
                                                                    (fun () -> Fixtures.lockReleased held)

                                                            let! _ = output
                                                            return ()
                                                        })
                                                    (fun () -> stopHost host)
                                        })
                        }
                    testCaseTask "clients share an explicit host which survives its last client"
                    <| fun () ->
                        task {
                            if not (OperatingSystem.IsLinux()) then
                                skiptest "Linux process regression"

                            return!
                                withDirectory
                                <| fun root ->
                                    task {
                                        let data = Path.Combine(root, "data")
                                        use provider = new MockProviderServer()
                                        provider.Configure data
                                        use host = start data root [ "host" ]
                                        let errors = host.StandardError.ReadToEndAsync()
                                        let output = host.StandardOutput.ReadToEndAsync()
                                        let path = data

                                        do!
                                            (Galatea.TestSupport.withAsyncCleanup
                                                (fun () ->
                                                    task {
                                                        do!
                                                            waitUntil "explicit host listens" (fun () ->
                                                                Fixtures.hasSharedHost path)

                                                        use first = new Client(data, root)
                                                        use second = new Client(data, root)
                                                        let! receipt = first.Message "a" "shared" "hold-response"
                                                        let session = text "session" receipt

                                                        do! provider.Entered.WaitAsync(TimeSpan.FromSeconds 10.)


                                                        second.Send(
                                                            TestJson.objectValue
                                                                [
                                                                    "v", box (FrameCodec.version)
                                                                    "type", box ("request")
                                                                    "id", box ("rename")
                                                                    "op", box ("session.rename")
                                                                    "args",
                                                                    box (
                                                                        (TestJson.objectValue
                                                                            [
                                                                                "session_id", box (session)
                                                                                "title",
                                                                                box ("\u5171\u540c\u4f1a\u8bdd")
                                                                            ])
                                                                    )
                                                                ]
                                                        )

                                                        let! renamed = second.Until(hasId "rename")

                                                        Expect.equal
                                                            (TestJson.operation renamed)
                                                            "session.rename"
                                                            "second client can change the same Session"

                                                        let! observed =
                                                            first.Until(fun item ->
                                                                TestJson.operation item = "session.detail"
                                                                && (match
                                                                        (TestJson.payload item).TryGetProperty "title"
                                                                    with
                                                                    | true, title -> title.GetString() = "共同会话"
                                                                    | false, _ -> false))


                                                        Expect.equal
                                                            (text "session" (TestJson.payload observed))
                                                            session
                                                            "other client sees the update"

                                                        first.Close()
                                                        let! awaited46 = second.Sessions "still-connected"
                                                        awaited46 |> ignore
                                                        second.Close()

                                                        Expect.isFalse
                                                            host.HasExited
                                                            "closing clients does not stop owned work"

                                                        provider.Release()
                                                        use later = new Client(data, root)

                                                        do!
                                                            waitUntil "accepted work finishes" (fun () ->
                                                                use store = agentStore data
                                                                store.Sessions() |> List.exists (answered store))

                                                        let! awaited48 = later.Sessions "saved"

                                                        let saved =
                                                            awaited48
                                                            |> List.find (fun item -> text "session" item = session)

                                                        Expect.equal
                                                            (text "title" saved)
                                                            "共同会话"
                                                            "same Session persists"

                                                        later.Close()

                                                        do! System.Threading.Tasks.Task.Delay(1300)

                                                        Expect.isFalse
                                                            host.HasExited
                                                            "idle shared host requires explicit shutdown"

                                                        return
                                                            Expect.equal
                                                                provider.RequestCount
                                                                1
                                                                "client changes do not duplicate model work"
                                                    })
                                                (fun () ->
                                                    task {
                                                        provider.Release()
                                                        return! stopHost host
                                                    }))

                                        let! awaited50 = errors
                                        Expect.equal host.ExitCode 0 (awaited50)
                                        Expect.isFalse (Fixtures.hasSharedHost path) "shutdown removes discovery"
                                        let! _ = output
                                        return ()
                                    }
                        }
                    testCaseTask "host serves Group requests and preserves the stored Session profile"
                    <| fun () ->
                        withDirectory (fun root ->
                            task {
                                let data = Path.Combine(root, "data")
                                Directory.CreateDirectory data |> ignore
                                File.WriteAllText(Path.Combine(data, "config.json"), "{}")
                                let storeDirectory = Config.storeDirectory data

                                do
                                    use store = Store.Open storeDirectory

                                    let settings: Settings =
                                        {
                                            providerProfile = None
                                            instructions = Some "Existing role"
                                            model = ""
                                            effort = None
                                            workspace =
                                                Galatea.Agent.Workspace.Dir(
                                                    root,
                                                    Galatea.Agent.WorkspaceAccess.ReadWrite
                                                )
                                            profile = Some "editor"
                                            rawPrompt = true
                                            tools = Set.empty
                                            mode = PermissionMode.Ask
                                        }

                                    store.CreateSession(
                                        settings,
                                        SessionLineage.Root None,
                                        None,
                                        DateTimeOffset.UtcNow,
                                        id = SessionId "existing"
                                    )
                                    |> Fixtures.ok
                                    |> ignore

                                use host = start data root [ "host" ]
                                let errors = host.StandardError.ReadToEndAsync()
                                let output = host.StandardOutput.ReadToEndAsync()

                                do!
                                    Galatea.TestSupport.withAsyncCleanup
                                        (fun () ->
                                            task {
                                                do!
                                                    waitUntil "group host listens" (fun () ->
                                                        Fixtures.hasSharedHost data || host.HasExited)

                                                if host.HasExited then
                                                    let! detail = errors
                                                    failtestf "Group host exited before listening: %s" detail

                                                use client = new Client(data, root)

                                                let! detail = client.Detail "profile" "existing"

                                                Expect.equal
                                                    (text "profile" detail)
                                                    "editor"
                                                    "profile visible at attach"

                                                client.SendRaw(
                                                    ClientProtocol.encode (
                                                        Request.Group("groups", GroupRequest.List(None, None))
                                                    )
                                                )

                                                let! listed = client.Until(hasId "groups")
                                                Expect.equal (TestJson.operation listed) "group" "new group envelope"

                                                Expect.equal
                                                    ((TestJson.payload listed)
                                                        .GetProperty("items")
                                                        .GetProperty("groups")
                                                        .GetArrayLength())
                                                    0
                                                    "old groups are offline"

                                                client.SendRaw
                                                    """{"kind":"channel","id":"legacy","operation":"list"}"""

                                                let! refused = client.Until(hasId "legacy")

                                                Expect.equal
                                                    (TestJson.operation refused)
                                                    "error"
                                                    "legacy requests are refused"
                                            })
                                        (fun () -> stopHost host)

                                let! detail = errors
                                Expect.equal host.ExitCode 0 detail
                                let! _ = output

                                use reopened = Store.Open storeDirectory
                                let stored = (reopened.Session(SessionId "existing")).Value.settings
                                Expect.equal (stored.profile, stored.rawPrompt) (Some "editor", true) "frozen settings"
                            })

                    testCaseTask "consecutive list commands attach through background host retirement"
                    <| fun () ->
                        task {
                            return!
                                withDirectory
                                <| fun root ->
                                    task {
                                        let data = Path.Combine(root, "data")

                                        use _host = stopBackgroundHostOnExit data root

                                        let! code, output, errors = command data root [ "list" ]
                                        Expect.equal code 0 errors
                                        Expect.equal output "" "a new application directory has no Sessions"

                                        let! code, output, errors = command data root [ "list" ]
                                        Expect.equal code 0 errors
                                        Expect.equal output "" "a second command succeeds during retirement or restart"

                                        do!
                                            waitUntil "background host stops" (fun () ->
                                                not (File.Exists(Fixtures.sharedSocketPath data)))
                                    }
                        }
                    testCaseTask "CLI list and stop drain snapshots across multiple Session pages"
                    <| fun () ->
                        withDirectory (fun root ->
                            task {
                                let data = Path.Combine(root, "data")
                                let selectors = [ for index in 1..40 -> sprintf "session-%02d" index ]

                                use _host = stopBackgroundHostOnExit data root

                                let! code, _, errors = command data root [ "list" ]
                                Expect.equal code 0 errors

                                let mutable supervisor = None

                                do!
                                    waitUntil "the background host releases its lock" (fun () ->
                                        match BackendDiscovery.claimSupervisor data with
                                        | Ok claim ->
                                            supervisor <- Some claim
                                            true
                                        | Error _ -> false)

                                do
                                    use _claim = supervisor.Value
                                    use store = Store.Open(Config.storeDirectory data)

                                    let settings =
                                        {
                                            providerProfile = None
                                            instructions = None
                                            model = "echo"
                                            effort = None
                                            workspace =
                                                Galatea.Agent.Workspace.Dir(
                                                    root,
                                                    Galatea.Agent.WorkspaceAccess.ReadWrite
                                                )
                                            profile = None
                                            rawPrompt = false
                                            tools = Set.empty
                                            mode = PermissionMode.Ask
                                        }

                                    for selector in selectors do
                                        store.CreateSession(
                                            settings,
                                            SessionLineage.Root None,
                                            None,
                                            DateTimeOffset.UtcNow,
                                            SessionId selector
                                        )
                                        |> Result.defaultWith failtest
                                        |> ignore

                                use host = start data root [ "host" ]
                                host.StandardInput.Close()

                                do!
                                    Galatea.TestSupport.withAsyncCleanup
                                        (fun () ->
                                            task {
                                                do! waitForHost host
                                                let! code, output, errors = command data root [ "list" ]
                                                Expect.equal code 0 errors

                                                let listed =
                                                    output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                                                    |> Array.map (fun line -> line.Split('\t')[0])

                                                Expect.equal
                                                    (Set.ofArray listed)
                                                    (Set.ofList selectors)
                                                    "all pages complete"

                                                Expect.hasLength listed selectors.Length "each Session appears once"

                                                let! code, output, errors =
                                                    command data root [ "stop"; selectors.Head ]

                                                Expect.equal code 0 errors

                                                Expect.stringContains
                                                    output
                                                    selectors.Head
                                                    "the targeted stop receives its receipt"

                                                let! code, _, errors = command data root [ "stop" ]
                                                Expect.equal code 0 errors

                                                do!
                                                    waitUntil "background host stops" (fun () ->
                                                        not (Fixtures.hasSharedHost data))
                                            })
                                        (fun () -> stopHost host)
                            })

                    testCaseTask "concurrent launches survive background host lock contention"
                    <| fun () ->
                        task {
                            return!
                                withDirectory
                                <| fun root ->
                                    task {
                                        let data = Path.Combine(root, "data")

                                        use _host = stopBackgroundHostOnExit data root

                                        let! results =
                                            System.Threading.Tasks.Task.WhenAll(
                                                [| command data root [ "list" ]; command data root [ "list" ] |]
                                            )

                                        for code, _, errors in results do
                                            Expect.equal code 0 ("both launches attach: " + errors)

                                        do!
                                            waitUntil "shared host retires after both commands" (fun () ->
                                                not (File.Exists(Fixtures.sharedSocketPath data)))
                                    }
                        }
                    testCaseTask "stop refuses an absent host"
                    <| fun () ->
                        task {
                            return!
                                withDirectory
                                <| fun root ->
                                    task {
                                        let data = Path.Combine(root, "data")

                                        for arguments in [ [ "stop" ] ] do
                                            use child = start data root arguments
                                            let errors = child.StandardError.ReadToEndAsync()
                                            let awaited52 = child.StandardInput.Close()
                                            awaited52

                                            do!
                                                (Galatea.TestSupport.withAsyncCleanup
                                                    (fun () ->
                                                        task {
                                                            let! awaited34 =
                                                                Galatea.TestSupport.TestWait.ForExit(child, 10000)

                                                            Expect.isTrue (awaited34) "refusal exits promptly"
                                                            Expect.equal child.ExitCode 2 "unsupported launch fails"
                                                            let! awaited53 = errors

                                                            Expect.isNotEmpty
                                                                (awaited53)
                                                                "failure explains the launch requirement"

                                                            return
                                                                Expect.isFalse
                                                                    (Directory.Exists data)
                                                                    "refusal does not create an owner or store"
                                                        })
                                                    (fun () ->
                                                        task {
                                                            if not child.HasExited then
                                                                child.Kill(true)
                                                                return! Galatea.TestSupport.TestWait.Exit(child)
                                                        }))

                                        return ()
                                    }
                        }
                    testCaseTask "status refuses an absent host and rejects unsupported arguments"
                    <| fun () ->
                        withDirectory (fun root ->
                            task {
                                let data = Path.Combine(root, "data")
                                let! code, output, errors = command data root [ "status"; "--json" ]
                                Expect.equal code 2 "status requires a running host"
                                Expect.isEmpty output "no status snapshot"
                                Expect.isNonEmpty errors "the absent host is explained"
                                Expect.isFalse (Directory.Exists data) "status does not initialize an idle host"

                                for arguments in
                                    [
                                        [ "status"; "--other" ]
                                        [ "delete"; "--force" ]
                                        [ "delete"; "name"; "--other" ]
                                    ] do
                                    let! code, output, errors = command data root arguments
                                    Expect.equal code 2 "unsupported arguments are refused"
                                    Expect.isEmpty output "usage goes to stderr"
                                    Expect.stringContains errors "Usage: galatea" "usage describes the command"

                                    Expect.isFalse
                                        (Directory.Exists data)
                                        "invalid commands leave application data untouched"
                            })

                    testCaseTask "status JSON, watch shutdown, and delete use the running host"
                    <| fun () ->
                        withDirectory (fun root ->
                            task {
                                let data = Path.Combine(root, "data")
                                Galatea.App.Common.AgentDirectory.initialize data

                                let child =
                                    use store = agentStore data

                                    let settings =
                                        {
                                            providerProfile = None
                                            instructions = None
                                            model = "stored-model"
                                            effort = None
                                            workspace =
                                                Galatea.Agent.Workspace.Dir(
                                                    root,
                                                    Galatea.Agent.WorkspaceAccess.ReadWrite
                                                )
                                            profile = None
                                            rawPrompt = false
                                            tools = Set.empty
                                            mode = PermissionMode.Ask
                                        }

                                    let create (selector: string) parent =
                                        store.CreateSession(
                                            settings,
                                            Fixtures.lineageFor
                                                store
                                                parent
                                                (if parent.IsNone then Some selector else None),
                                            None,
                                            DateTimeOffset.UtcNow,
                                            ?id =
                                                (if parent.IsNone then
                                                     Some(Galatea.App.Backend.Selectors.session selector)
                                                 else
                                                     None)
                                        )
                                        |> Result.defaultWith failtest

                                    let active = create "active" None
                                    let child = create "" (Some active.id)
                                    let archived = create "archived" None

                                    store.UpdateSession(archived.id, fun session -> { session with closed = true })
                                    |> ignore

                                    create "extra" None |> ignore
                                    let database = Path.Combine(store.Directory, "galatea.sqlite")

                                    use db =
                                        new Microsoft.Data.Sqlite.SqliteConnection(
                                            $"Data Source={database};Pooling=False"
                                        )

                                    db.Open()
                                    use insert = db.CreateCommand()

                                    insert.CommandText <-
                                        """WITH RECURSIVE n(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM n WHERE i<1597)
                                        INSERT INTO sessions(id,root_id,title,settings,spent,created_at,last_activity_at)
                                        SELECT printf('bulk-%04d',i),printf('bulk-%04d',i),@title,settings,spent,created_at,last_activity_at
                                        FROM sessions,n WHERE selector='extra';
                                        UPDATE sessions SET title=@title WHERE closed=0"""

                                    insert.Parameters.AddWithValue("@title", String('<', 512)) |> ignore
                                    insert.ExecuteNonQuery() |> ignore
                                    let (SessionId child) = child.id
                                    child

                                use host = start data root [ "host" ]
                                let errors = host.StandardError.ReadToEndAsync()
                                let hostOutput = host.StandardOutput.ReadToEndAsync()

                                do!
                                    Galatea.TestSupport.withAsyncCleanup
                                        (fun () ->
                                            task {
                                                do!
                                                    waitUntil "host listens" (fun () ->
                                                        host.HasExited || Fixtures.hasSharedHost data)

                                                if host.HasExited then
                                                    let! error = errors
                                                    failtestf "The host exited before listening: %s" error

                                                let! code, output, error = command data root [ "status"; "--json" ]
                                                Expect.equal code 0 error
                                                let lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                                                Expect.hasLength lines 1 "status prints one compact snapshot"
                                                let snapshot = parse lines[0]

                                                Expect.equal
                                                    (snapshot.GetProperty("pid").GetInt32())
                                                    host.Id
                                                    "the running host's PID"

                                                let sessions =
                                                    snapshot.GetProperty("sessions").EnumerateArray() |> Seq.toList

                                                Expect.hasLength
                                                    sessions
                                                    1600
                                                    "status merges every page including the parent and child"

                                                Expect.equal
                                                    (sessions |> List.map (text "session") |> Set.ofList |> Set.count)
                                                    1600
                                                    "unique IDs"

                                                Expect.isTrue
                                                    (sessions
                                                     |> List.forall (fun row -> text "title" row = String('<', 512)))
                                                    "512-byte titles"

                                                use raw = new Client(data, root)
                                                do! checkStatusPage raw None 0

                                                let parent =
                                                    sessions
                                                    |> List.find (fun session -> text "selector" session = "active")

                                                let child =
                                                    sessions
                                                    |> List.find (fun session -> text "session" session = child)

                                                Expect.equal
                                                    (text "parent" child)
                                                    (text "session" parent)
                                                    "the JSON identifies the parent"

                                                let parentIndex =
                                                    sessions
                                                    |> List.findIndex (fun row ->
                                                        text "session" row = text "session" parent)

                                                Expect.equal
                                                    (text "session" sessions[parentIndex + 1])
                                                    (text "session" child)
                                                    "merged JSON retains tree order"

                                                let! code, output, error = command data root [ "status" ]
                                                Expect.equal code 0 error

                                                Expect.stringContains
                                                    output
                                                    ("Host PID " + string host.Id)
                                                    "human-readable host facts"

                                                Expect.stringContains
                                                    output
                                                    ("\n  " + text "session" child)
                                                    "child is indented"

                                                use watch = start data root [ "status"; "--json"; "--watch" ]
                                                let watchErrors = watch.StandardError.ReadToEndAsync()

                                                do!
                                                    Galatea.TestSupport.withAsyncCleanup
                                                        (fun () ->
                                                            task {
                                                                use deadline =
                                                                    new CancellationTokenSource(
                                                                        TimeSpan.FromSeconds 10.
                                                                    )

                                                                let! first =
                                                                    watch.StandardOutput.ReadLineAsync(
                                                                        deadline.Token
                                                                    )

                                                                let! next =
                                                                    watch.StandardOutput.ReadLineAsync(
                                                                        deadline.Token
                                                                    )

                                                                let first, next =
                                                                    parse (nonNull first), parse (nonNull next)

                                                                Expect.equal
                                                                    (text "instance" first)
                                                                    (text "instance" next)
                                                                    "same host during watch"

                                                                Expect.isGreaterThan
                                                                    (next.GetProperty("uptime_ms").GetInt64())
                                                                    (first.GetProperty("uptime_ms").GetInt64())
                                                                    "watch refreshes the facts"

                                                                Expect.equal
                                                                    (kill (watch.Id, 15))
                                                                    0
                                                                    "send SIGTERM to watch"

                                                                do! watch.WaitForExitAsync(deadline.Token)
                                                                let! error = watchErrors
                                                                Expect.equal watch.ExitCode 0 error
                                                            })
                                                        (fun () -> stopHost watch)

                                                let! code, _, error = command data root [ "delete"; "active" ]
                                                Expect.equal code 2 "open tree requires force"

                                                Expect.stringContains
                                                    error
                                                    "still open or active"
                                                    "the live refusal is explained"

                                                let! code, output, error = command data root [ "delete"; "archived" ]
                                                Expect.equal code 0 error

                                                Expect.stringContains
                                                    output
                                                    "Deleted archived (1 Session(s) removed)."
                                                    "closed deletion confirmed"

                                                let! code, output, error =
                                                    command data root [ "delete"; "--force"; "active" ]

                                                Expect.equal code 0 error

                                                Expect.stringContains
                                                    output
                                                    "Deleted active (2 Session(s) removed)."
                                                    "forced subtree deletion confirmed"

                                                let! code, output, error =
                                                    command data root [ "delete"; "extra"; "--force" ]

                                                Expect.equal code 0 error

                                                Expect.stringContains
                                                    output
                                                    "Deleted extra (1 Session(s) removed)."
                                                    "trailing force flag accepted"

                                                let! code, output, error = command data root [ "status"; "--json" ]
                                                Expect.equal code 0 error

                                                Expect.equal
                                                    ((parse output).GetProperty("sessions").GetArrayLength())
                                                    1597
                                                    "only bulk Sessions survive"

                                                Expect.isTrue
                                                    (((parse output).GetProperty("sessions").EnumerateArray())
                                                     |> Seq.forall (fun row ->
                                                         (nonNull (text "session" row))
                                                             .StartsWith("bulk-", StringComparison.Ordinal)))
                                                    "deleted Sessions disappear"
                                            })
                                        (fun () -> stopHost host)

                                let! error = errors
                                Expect.equal host.ExitCode 0 error
                                let! _ = hostOutput
                                return ()
                            })
                ]
        ]
