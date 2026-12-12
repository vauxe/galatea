module Galatea.App.HostProcessTests

open Galatea.Core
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

let private parse (text: string) =
    use document = JsonDocument.Parse text
    document.RootElement.Clone()

let private text name (value: JsonElement) =
    if name = "id" || not (fst (value.TryGetProperty "v")) then
        value.GetProperty(name: string).GetString()
    else
        (TestJson.payload value).GetProperty(name: string).GetString()

let private hasId id (value: JsonElement) = TestJson.notificationId value = Some id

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

let private withHostDirectory action =
    Fixtures.withDirectory "galatea-host-" (fun root -> action root (Path.Combine(root, "data")))

let private onExit (cleanup: unit -> Task<unit>) =
    { new IAsyncDisposable with
        member _.DisposeAsync() = ValueTask(cleanup () :> Task)
    }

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

    member this.Send(request: Request) =
        this.SendRaw(ClientProtocol.encode request)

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

    member this.Message id selector message =
        task {
            let subscription = "subscribe-" + id
            this.Send(Request.Subscribe(subscription, Some selector))
            let! _ = this.Until(hasId subscription)

            let setup =
                { SessionSetup.empty with
                    workdir = Some(AbsolutePath.create work)
                }

            this.Send(
                Request.Message
                    {
                        id = id
                        text = message
                        attachments = []
                        non_interactive = false
                        context_only = false
                        json_schema = None
                        command = None
                        admission = MessageAdmission.Default
                        target = MessageTarget.Selector(selector, setup)
                    }
            )

            let! receipt = this.Until(hasId id)
            Expect.equal (TestJson.operation receipt) "session.message" (receipt.GetRawText())
            return receipt
        }

    member this.Detail id target =
        task {
            this.Send(Request.GetSession(id, target))
            let! frame = this.Until(hasId id)
            return (TestJson.payload frame).GetProperty("detail")
        }

    member this.Sessions id =
        task {
            this.Send(Request.Sessions(id, SessionsQuery.empty))
            let! frame = this.Until(hasId id)

            return
                (TestJson.payload frame).GetProperty("items").GetProperty("entries").EnumerateArray()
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

let rec private checkStatusPage (raw: Client) cursor count =
    task {
        raw.Send(Request.HostStatus("bounded", cursor, None))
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

let private killProcessOnExit (child: Process) =
    onExit (fun () ->
        task {
            if not child.HasExited then
                child.Kill(true)
                return! Galatea.TestSupport.TestWait.Exit(child)
        })

let private commandWithInput data work arguments (input: string) =
    task {
        use child = start data work arguments
        use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
        let token = deadline.Token

        use _cleanup = killProcessOnExit child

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
    }

let private command data work arguments = commandWithInput data work arguments ""

let private stopBackgroundHostOnExit data root =
    onExit (fun () ->
        task {
            if File.Exists(Fixtures.sharedSocketPath data) then
                let! code, _, errors = command data root [ "stop" ]

                if code <> 0 then
                    Expect.stringContains errors "No background host is running" errors
        })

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

let private stopHostOnExit host = onExit (fun () -> stopHost host)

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
                        [], WorktreeRequest.List None, false
                        [ "list"; "--json" ], WorktreeRequest.List None, true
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
                    | CliInvocation.Attach(SessionSelection.ContinueWorkdir workdir, _) ->
                        Expect.equal workdir.value (Path.GetFullPath cwd) "target directory is canonical"
                    | _ -> failtest "Expected an interactive continue."

                match parsed [ "-p"; "-c"; "--workdir"; "." ] with
                | CliInvocation.Print options ->
                    Expect.equal
                        options.selection
                        (SessionSelection.ContinueWorkdir(AbsolutePath.create cwd))
                        "working directory selects the Session"

                    Expect.isNone options.binding.workdir "continuation preserves the selected workspace"
                | _ -> failtest "Expected a headless continuation."

                for flag in [ "-r"; "--resume" ] do
                    Expect.equal
                        (parsed [ flag; "saved" ])
                        (CliInvocation.Attach(SessionSelection.Resume "saved", BindingRequest.empty))
                        "interactive resume"

                match parsed [ "-r"; "saved"; "--provider"; "mock" ] with
                | CliInvocation.Attach(SessionSelection.Resume "saved", binding) ->
                    Expect.equal binding.provider (Some "mock") "explicit provider"
                    Expect.isNone binding.workdir "no implicit grant of the launch directory"
                | _ -> failtest "Expected an interactive provider binding."

                match parsed [ "-r"; "saved"; "--provider"; "mock"; "--model"; "chosen"; "--workdir"; "." ] with
                | CliInvocation.Attach(SessionSelection.Resume "saved", binding) ->
                    Expect.equal binding.model (Some "chosen") "model override"
                    Expect.equal binding.workdir (Some(AbsolutePath.create (Path.GetFullPath cwd))) "selected workspace"
                | _ -> failtest "Expected an interactive workspace binding."

                match parsed [ "--permission-mode"; "default"; "--escalation"; "auto" ] with
                | CliInvocation.Open setup ->
                    Expect.equal setup.permission_mode (Some PermissionMode.Default) "interactive mode"
                    Expect.equal setup.escalation (Some EscalationPolicy.Auto) "interactive escalation"
                | _ -> failtest "Expected an interactive Session."

                match parsed [ "-r"; "saved"; "--permission-mode"; "plan"; "--escalation"; "deny" ] with
                | CliInvocation.Attach(SessionSelection.Resume "saved", binding) ->
                    Expect.equal binding.permission_mode (Some PermissionMode.Plan) "resume mode"
                    Expect.equal binding.escalation (Some EscalationPolicy.Deny) "resume escalation"
                | _ -> failtest "Expected an interactive resume."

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

                    Expect.equal options.binding.permission_mode (Some PermissionMode.Plan) "mode"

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
                        [ "-r"; "saved"; "--provider"; " " ]
                        [ "-r"; "saved"; "--workdir"; "missing-directory-56391" ]
                        [ "-p"; "--permission-mode"; "unknown" ]
                        [ "-p"; "--max-budget"; "0" ]
                        [ "-p"; "--max-budget"; "9223372036854775808" ]
                        [ "-p"; "--workdir"; "missing-directory-56391" ]
                    ] do
                    Expect.isError (parse bad) (sprintf "refused arguments %O" bad)

            testCase "CLI options accept inline values and refuse values on switches"
            <| fun () ->
                let cwd = Directory.GetCurrentDirectory()
                let parse args = CliArgs.parse cwd (List.toArray args)

                for flag, text in
                    [
                        "--resume", "saved"
                        "--output-format", "json"
                        "--workdir", "."
                        "--provider", "mock"
                        "--model", "chosen=alias"
                        "--effort", "high"
                        "--profile", "review"
                        "--tools", ""
                        "--permission-mode", "plan"
                        "--max-budget", "123"
                        "--json-schema", """{"type":"object"}"""
                    ] do
                    let separate = parse [ "-p"; flag; text ] |> Result.defaultWith failtest
                    Expect.equal (parse [ "-p"; $"{flag}={text}" ]) (Ok separate) flag

                for flag in [ "--print"; "--continue"; "--fork"; "--worktree" ] do
                    Expect.equal (parse [ $"{flag}=false" ]) (Error $"{flag} does not take a value.") flag

                for args, diagnostic in
                    [
                        [ "-p"; "--model"; "--worktree" ], "--model requires a value."
                        [ "-p"; "--output-format"; "--"; "json" ], "--output-format requires a value."
                        [ "-r"; "saved"; "--resume=other" ], "Duplicate option: --resume=other"
                        [ "-p"; "--unknown=value" ], "Unknown option: --unknown=value"
                    ] do
                    Expect.equal (parse args) (Error diagnostic) diagnostic

            testCase "headless launch flags preserve creation settings and typed tool overrides"
            <| fun () ->
                let cwd = Directory.GetCurrentDirectory()
                let parse args = CliArgs.parse cwd (List.toArray args)

                let parsed args =
                    parse args |> Result.defaultWith failtest

                match
                    parsed
                        [
                            "-p"
                            "--output-format"
                            "json"
                            "--worktree"
                            "--profile"
                            "review"
                            "--system-prompt=- Stay in scope."
                            "--tools"
                            " read, shell "
                            "--permission-mode"
                            "default"
                            "--escalation"
                            "ask"
                            "--"
                            "-prompt"
                        ]
                with
                | CliInvocation.Print options ->
                    Expect.equal options.selection SessionSelection.New "a worktree starts with a new Session"
                    Expect.equal options.format PrintFormat.Json "JSON output format"
                    Expect.equal options.prompt (Some "-prompt") "positional prompt"
                    Expect.equal options.creation.worktree (Some true) "request worktree isolation"
                    Expect.equal options.creation.profile (Some "review") "use the selected profile"
                    Expect.equal options.creation.instructions (Some "- Stay in scope.") "raw instructions"
                    Expect.equal options.creation.raw_prompt (Some true) "replace the system prompt"
                    Expect.equal options.binding.tools (Some [ "read"; "shell" ]) "trim tool names"
                    Expect.equal options.binding.permission_mode (Some PermissionMode.Default) "permission mode"
                    Expect.equal options.binding.escalation (Some EscalationPolicy.Ask) "print escalation"
                | _ -> failtest "Expected print execution."

                match parsed [ "-p"; "--append-system-prompt=--help"; "--permission-mode"; "plan" ] with
                | CliInvocation.Print options ->
                    Expect.equal options.creation.instructions (Some "--help") "additional instructions"
                    Expect.equal options.creation.raw_prompt (Some false) "keep the standard system instructions"
                    Expect.equal options.binding.permission_mode (Some PermissionMode.Plan) "permission mode"
                | _ -> failtest "Expected print execution."

                match parsed [ "-p"; "-r"; "saved"; "--tools"; ""; "--permission-mode"; "default" ] with
                | CliInvocation.Print options ->
                    Expect.equal options.selection (SessionSelection.Resume "saved") "reuse a stored Session"
                    Expect.equal options.format PrintFormat.Text "default output format"
                    Expect.equal options.binding.tools (Some []) "explicitly disable every tool"
                    Expect.equal options.binding.permission_mode (Some PermissionMode.Default) "permission mode"
                | _ -> failtest "Expected print execution."

                for flag in [ "-w"; "--worktree" ] do
                    match parsed [ flag ] with
                    | CliInvocation.Open setup ->
                        Expect.equal setup.worktree (Some true) "request worktree isolation"

                        Expect.equal
                            setup.workdir
                            (Some(AbsolutePath.create (Path.GetFullPath cwd)))
                            "the draft starts from the launch directory"
                    | _ -> failtest "Expected an interactive worktree draft."

                for bad in
                    [
                        [ "-w"; "-c" ]
                        [ "--print"; "-r"; "saved"; "--worktree" ]
                        [ "-p"; "--system-prompt"; "replace"; "--append-system-prompt"; "append" ]
                        [ "-p"; "--system-prompt"; "--worktree" ]
                        [ "-p"; "--system-prompt=x"; "--system-prompt"; "duplicate" ]
                        [ "-p"; "-c"; "--profile"; "review" ]
                        [ "-p"; "-r"; "saved"; "--system-prompt"; "replace" ]
                        [ "-p"; "-r"; "saved"; "--append-system-prompt"; "append" ]
                        [ "--profile"; "review" ]
                        [ "-w"; "--tools"; "read" ]
                        [ "-p"; "--tools"; "read,,shell" ]
                        [ "-p"; "--tools"; "read, read" ]
                        [ "-p"; "--tools"; " " ]
                    ] do
                    Expect.isError (parse bad) (sprintf "refused arguments %O" bad)

            testCase "name and fork flags parse and enforce their scope"
            <| fun () ->
                let cwd = Directory.GetCurrentDirectory()
                let parse args = CliArgs.parse cwd (List.toArray args)

                let parsed args =
                    parse args |> Result.defaultWith failtest

                match parsed [ "--name=Draft title" ] with
                | CliInvocation.Open setup ->
                    Expect.equal setup.title (Some "Draft title") "initial interactive Session title"
                | _ -> failtest "Expected an interactive draft."

                match parsed [ "-p"; "-n"; "Print title" ] with
                | CliInvocation.Print options ->
                    Expect.equal options.selection SessionSelection.New "a new print Session"
                    Expect.equal options.creation.title (Some "Print title") "short name option"
                | _ -> failtest "Expected a print invocation."

                match parsed [ "-p"; "--continue"; "--fork"; "--name"; "Branch" ] with
                | CliInvocation.Print options ->
                    Expect.equal
                        options.selection
                        (SessionSelection.Fork(SessionSelection.ContinueWorkdir(AbsolutePath.create cwd), Some "Branch"))
                        "the Session title applies to the fork"

                | _ -> failtest "Expected a print fork."

                Expect.equal
                    (parsed [ "--resume"; "saved"; "--fork" ])
                    (CliInvocation.Attach(
                        SessionSelection.Fork(SessionSelection.Resume "saved", None),
                        BindingRequest.empty
                    ))
                    "interactive resume attaches to the fork"

                for bad in
                    [
                        [ "-p"; "--resume"; "saved"; "-n"; "Name" ]
                        [ "-p"; "--continue"; "--name"; "Name" ]
                        [ "--resume"; "saved"; "--name"; "Name" ]
                        [ "--fork" ]
                        [ "-p"; "-n"; " " ]
                        [ "-p"; "-n"; String('é', 257) ]
                        [ "-p"; "-n"; "First"; "--name=Second" ]
                    ] do
                    Expect.isError (parse bad) (sprintf "refused arguments %O" bad)

            testCase "extra directory flags resolve from launch cwd and bind only to the selected target"
            <| fun () ->
                Fixtures.withDirectorySync "cli-extra-dirs-" (fun root ->
                    let launch = Directory.CreateDirectory(Path.Combine(root, "launch")).FullName
                    let primary = Directory.CreateDirectory(Path.Combine(root, "primary")).FullName
                    let writable = Directory.CreateDirectory(Path.Combine(root, "writable")).FullName
                    let readOnly = Directory.CreateDirectory(Path.Combine(root, "read only")).FullName
                    let other = Directory.CreateDirectory(Path.Combine(root, "other")).FullName
                    Directory.CreateSymbolicLink(Path.Combine(launch, "alias"), readOnly) |> ignore

                    let canonical path =
                        HostFilePath.resolveRealPath path |> Result.defaultWith failtest

                    let parse args =
                        CliArgs.parse launch (Array.ofList args)

                    let parsed args =
                        parse args |> Result.defaultWith failtest

                    let flags = [ "--add-dir=../writable/."; "--add-dir-ro=alias"; "--add-dir"; other ]

                    let expected: ExtraDir list option =
                        Some
                            [
                                {
                                    path = canonical writable
                                    access = WorkspaceAccess.ReadWrite
                                }
                                {
                                    path = canonical readOnly
                                    access = WorkspaceAccess.ReadOnly
                                }
                                {
                                    path = canonical other
                                    access = WorkspaceAccess.ReadWrite
                                }
                            ]

                    for prefix in [ []; [ "-w" ] ] do
                        match parsed (prefix @ flags) with
                        | CliInvocation.Open setup ->
                            Expect.equal setup.extra_dirs expected "the interactive draft carries the grants"
                        | _ -> failtest "Expected a new interactive draft."

                    match parsed ([ "-p"; "--workdir"; primary ] @ flags) with
                    | CliInvocation.Print options ->
                        Expect.equal options.creation.extra_dirs expected "the new Session carries the grants"
                        Expect.isNone options.binding.extra_dirs "no binding override for creation"
                    | _ -> failtest "Expected a new headless Session."

                    for selection in [ [ "-c" ]; [ "-r"; "saved" ] ] do
                        match parsed ("-p" :: selection @ flags) with
                        | CliInvocation.Print options ->
                            Expect.equal options.binding.extra_dirs expected "idle admission updates the grants"
                            Expect.isNone options.creation.extra_dirs "the target is an existing Session"
                        | _ -> failtest "Expected a headless continuation."

                    Expect.isError (parse ("-c" :: flags)) "interactive continuation has no binding override"
                    Expect.isError (parse ([ "-r"; "saved" ] @ flags)) "interactive resume has no binding override"

                    let tooMany =
                        [
                            for index in 0 .. ClientLimits.maxExtraDirs do
                                let dir = Directory.CreateDirectory(Path.Combine(root, $"extra-{index}")).FullName
                                if index % 2 = 0 then "--add-dir" else "--add-dir-ro"
                                dir
                        ]

                    Expect.isOk (parse (List.take (2 * ClientLimits.maxExtraDirs) tooMany)) "up to 16 grants"
                    Expect.isError (parse tooMany) "the limit spans both flags"

                    File.WriteAllText(Path.Combine(launch, "file"), "not a directory")

                    for bad in
                        [
                            [ "--add-dir" ]
                            [ "--add-dir"; "--add-dir-ro"; other ]
                            [ "--add-dir-ro"; "" ]
                            [ "--add-dir-ro"; "missing" ]
                            [ "--add-dir"; "file" ]
                        ] do
                        Expect.isError (parse bad) (sprintf "refused arguments %O" bad))

            testCase "extra directory flags reject root and duplicate directories after resolving aliases"
            <| fun () ->
                Fixtures.withDirectorySync "cli-extra-validation-" (fun root ->
                    let launch = Directory.CreateDirectory(Path.Combine(root, "launch")).FullName
                    let primary = Directory.CreateDirectory(Path.Combine(launch, "primary")).FullName
                    let launchAlias = Path.Combine(root, "launch-alias")
                    let filesystemRoot = Path.GetPathRoot launch |> nonNull
                    Directory.CreateSymbolicLink(launchAlias, launch) |> ignore

                    Directory.CreateSymbolicLink(Path.Combine(launch, "primary-alias"), primary)
                    |> ignore

                    Directory.CreateSymbolicLink(Path.Combine(launch, "root-alias"), filesystemRoot)
                    |> ignore

                    let parse args =
                        CliArgs.parse launchAlias (Array.ofList args)

                    for args, diagnostic in
                        [
                            [ "--add-dir"; filesystemRoot ], "non-root"
                            [ "--add-dir-ro"; "root-alias" ], "non-root"
                            [ "--add-dir"; "primary"; "--add-dir"; primary ], "duplicates another extra directory"
                            [ "--add-dir"; "primary"; "--add-dir-ro"; "primary-alias" ],
                            "duplicates another extra directory"
                            [ "--add-dir"; "." ], "duplicates the working directory"
                            [ "-p"; "--add-dir-ro"; "primary-alias"; "--workdir"; primary ],
                            "duplicates the working directory"
                        ] do
                        let arguments = String.concat " " args

                        match parse args with
                        | Error reason -> Expect.stringContains reason diagnostic $"refused arguments {arguments}"
                        | Ok _ -> failtest $"Expected refusal for {arguments}."

                    for args in
                        [
                            [ "-w"; "--add-dir-ro"; "." ]
                            [ "-p"; "-w"; "--workdir"; primary; "--add-dir-ro"; "primary-alias" ]
                            [ "-p"; "-r"; "saved"; "--add-dir"; "." ]
                            [ "-p"; "-c"; "--add-dir-ro"; "." ]
                            [ "-p"; "--workdir"; primary; "--add-dir"; "." ]
                        ] do
                        let arguments = String.concat " " args
                        Expect.isOk (parse args) $"accepted arguments {arguments}")

            testCase "existing directories with control characters are refused before encoding"
            <| fun () ->
                Fixtures.withDirectorySync "cli-path-" (fun root ->
                    let directory =
                        Directory.CreateDirectory(Path.Combine(root, "invalid\npath")).FullName

                    for flag in [ "-p"; "-c" ] do
                        Expect.isError
                            (CliArgs.parse root [| flag; "--workdir"; directory |])
                            "absolute path validation returns an expected refusal"

                    Expect.isError
                        (CliArgs.parse root [| "--add-dir"; directory |])
                        "an extra directory must also be an encodable absolute path")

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

let private runReply id session status =
    ServerFrame.Reply(
        id,
        HostReply.Run
            {
                storeId = "store"
                commandId = "command"
                sessionId = session
                inputId = "input"
                status = status
                attempts = 1L
            }
    )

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
                            | Request.Run(id, RunRequest.Lookup(RunKey.Input "input")) ->
                                incoming.Writer.TryWrite(runReply id canonical (RunStatus.Answered "assistant"))
                                |> ignore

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
                         | Request.Run _ -> "run"
                         | Request.ReadHistory(_, { view = HistoryReadView.RecordText _ }) -> "record_text"
                         | _ -> "unexpected")
                     |> Seq.toList)
                    [
                        "subscribe"
                        "message"
                        if stage = "retained text" then
                            "run"
                            "record_text"
                    ]
                    "no Cancel was sent"
        }

type private ForkAdmissionScenario =
    | InterruptWhileForking
    | InterruptBeforeMessage
    | InterruptAfterMessage
    | InvalidReceipt of admitted: bool

let private forkAdmissionTests =
    testList
        "fork admission"
        [
            for scenario, label in
                [
                    InterruptWhileForking, "interruption during the fork exchange removes the confirmed fork"
                    InterruptBeforeMessage, "interruption before sending the message removes the fork"
                    InterruptAfterMessage, "interruption after sending the message retains the admitted fork"
                    InvalidReceipt true, "an invalid receipt retains the fork when the head has advanced"
                    InvalidReceipt false, "an invalid receipt removes the fork when the head is unchanged"
                ] do
                testCaseTask label
                <| fun () ->
                    task {
                        use stop = new CancellationTokenSource()
                        use output = new StringWriter()
                        let source = SessionTarget.ofSelector "source"
                        let sent = ConcurrentQueue<Request>()
                        let incoming = Channel.CreateUnbounded<ServerFrame>()

                        let emit frame =
                            incoming.Writer.TryWrite frame |> ignore

                        let mutable fork = ""
                        let mutable forkHead = None

                        let connection =
                            { new IClientConnection with
                                member _.Read token =
                                    task {
                                        let! frame = incoming.Reader.ReadAsync token

                                        match frame with
                                        | ServerFrame.Reply(_, HostReply.Subscribed _) when
                                            scenario = InterruptBeforeMessage
                                            ->
                                            stop.Cancel()
                                        | _ -> ()

                                        return Some(Ok frame)
                                    }

                                member _.Reconnect _ =
                                    Task.FromResult(Error "unexpected reconnect")

                                member _.Close() = Task.CompletedTask

                                member _.Send(request, token) =
                                    token.ThrowIfCancellationRequested()
                                    sent.Enqueue request

                                    match request with
                                    | Request.GetSession(id, session) ->
                                        let detail =
                                            { QueryResponseFixtures.snapshot session with
                                                head = forkHead
                                            }

                                        emit (ServerFrame.Reply(id, HostReply.SessionDetail detail))
                                    | Request.Control(id, ControlRequest.Fork(_, selector, _)) ->
                                        fork <- SessionTarget.ofSelector selector

                                        if scenario = InterruptWhileForking then
                                            stop.Cancel()

                                        emit (
                                            ServerFrame.Reply(
                                                id,
                                                HostReply.Accepted(AdmissionKind.Control, fork, "", 0L)
                                            )
                                        )
                                    | Request.SubscribeSession(id, session) ->
                                        emit (ServerFrame.Reply(id, HostReply.Subscribed(Some session)))
                                    | Request.Message message ->
                                        match scenario with
                                        | InterruptAfterMessage ->
                                            stop.Cancel()

                                            emit (
                                                ServerFrame.Reply(
                                                    message.id,
                                                    HostReply.Accepted(AdmissionKind.Message, fork, "input", 1L)
                                                )
                                            )
                                        | InvalidReceipt admitted ->
                                            forkHead <- if admitted then Some "input" else None
                                            emit (ServerFrame.Reply(message.id, HostReply.Quitting))
                                        | _ -> failtest "interruption was supposed to prevent sending the message"
                                    | Request.Control(id, ControlRequest.Cancel(session, _)) ->
                                        emit (
                                            ServerFrame.Reply(
                                                id,
                                                HostReply.Accepted(AdmissionKind.Control, session, "", 0L)
                                            )
                                        )
                                    | Request.DeleteSession(id, session, _) ->
                                        emit (ServerFrame.Reply(id, HostReply.Deleted(session, 1)))
                                    | _ -> failtestf "Unexpected request ID %s" (Request.id request)

                                    Task.FromResult(Ok())
                            }

                        let options =
                            match
                                CliArgs.parse
                                    (Directory.GetCurrentDirectory())
                                    [| "-p"; "--resume"; source; "--fork"; "prompt" |]
                            with
                            | Ok(CliInvocation.Print options) -> options
                            | _ -> failtest "expected print options"

                        let! outcome =
                            PrintClient.runWithAdmissionTimeout
                                (TimeSpan.FromSeconds 2.)
                                options
                                "prompt"
                                (PrintClient.RunOutput(options.format, output))
                                connection
                                stop.Token

                        let reason =
                            match scenario with
                            | InvalidReceipt _ -> Response.mismatch
                            | _ -> "The headless turn was interrupted."

                        Expect.equal outcome (Error reason) "preserve the headless error"

                        let prefix = if scenario = InterruptWhileForking then 2 else 4

                        match scenario, (sent |> Seq.skip prefix |> Seq.toList) with
                        | (InterruptWhileForking | InterruptBeforeMessage), [ Request.DeleteSession(_, session, true) ] ->
                            Expect.equal session fork "forced cleanup targets the fork before message submission"
                        | InterruptAfterMessage,
                          [ Request.Message _; Request.Control(_, ControlRequest.Cancel(session, Some "input")) ] ->
                            Expect.equal session fork "the admitted turn is cancelled and keeps its Session"
                        | InvalidReceipt true, [ Request.Message _; Request.GetSession(_, session) ] ->
                            Expect.equal session fork "admission is checked on the fork"
                        | InvalidReceipt false,
                          [ Request.Message _; Request.GetSession(_, observed); Request.DeleteSession(_, removed, true) ] ->
                            Expect.equal observed fork "admission is checked on the fork"
                            Expect.equal removed fork "forced cleanup targets the unadmitted fork"
                        | _, requests ->
                            failtestf
                                "Unexpected tail request IDs %s"
                                (requests |> List.map Request.id |> String.concat ", ")
                    }
        ]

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

let private answerSchema =
    """{"type":"object","properties":{"answer":{"type":"string"}},"required":["answer"],"additionalProperties":false}"""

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
                            workspace = WorkspaceSnapshot.Dir(workdir, WorkspaceAccess.ReadWrite)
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
                                        WorkspaceAccess.ReadWrite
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
                            | Request.Run(id, RunRequest.Lookup(RunKey.Input "input")) ->
                                emit (
                                    runReply
                                        id
                                        "session"
                                        (if stage = "missing commit" then
                                             RunStatus.Failed
                                         else
                                             RunStatus.Answered "retained")
                                )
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
                            (if complete then chunk + tail else "")
                            "only complete committed text"

                        Expect.isFalse
                            (sent
                             |> Seq.exists (function
                                 | Request.Control _ -> true
                                 | _ -> false))
                            "settlement observed during output collection disarms cancellation"
                    }

            for stage in [ "suffix"; "divergent" ] do
                testCaseTask ("text waits for the final answer after a " + stage + " commit")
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
                                Expect.equal (writer.ToString()) "" "provisional text stays off stdout"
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
                            | Request.Run(id, RunRequest.Lookup(RunKey.Input "input")) ->
                                emit (runReply id "session" (RunStatus.Answered "next"))
                            | _ -> failtest "unexpected request"

                        let connection, _ = scriptedPrint observe handle
                        let output = PrintClient.RunOutput(PrintFormat.Text, writer)

                        let! result =
                            PrintClient.run (printOptions PrintFormat.Text) "prompt" output connection deadline.Token

                        output.Finish result

                        Expect.isOk result "only the selected answer is final"

                        Expect.equal
                            (writer.ToString())
                            (" next step" + Environment.NewLine)
                            "no tool step or provisional text"
                    }

            testCaseTask "print checks the committed text against its schema before reporting success"
            <| fun () ->
                task {
                    use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                    use writer = new StringWriter()

                    let handle emit =
                        function
                        | Request.Message message ->
                            Expect.equal message.json_schema (Some answerSchema) "the Host receives the schema"

                            [
                                ServerFrame.Reply(
                                    message.id,
                                    HostReply.Accepted(AdmissionKind.Message, "session", "input", 1L)
                                )
                                input
                                delta """{"answer":"from the stream"}"""
                                committed "invalid" """{"answer":123}""" []
                                finished
                            ]
                            |> List.iter emit
                        | Request.Run(id, RunRequest.Lookup(RunKey.Input "input")) ->
                            emit (runReply id "session" (RunStatus.Answered "invalid"))
                        | _ -> failtest "unexpected request"

                    let connection, _ = scriptedPrint ignore handle
                    let output = PrintClient.RunOutput(PrintFormat.Json, writer)

                    let options =
                        { printOptions PrintFormat.Json with
                            jsonSchema = Some answerSchema
                        }

                    let! result = PrintClient.run options "prompt" output connection deadline.Token

                    match result with
                    | Error reason ->
                        Expect.stringContains reason "JSON schema validation" "print catches the invalid commit"
                    | Ok() -> failtest "print accepted text that doesn't match its schema"

                    output.Finish result
                    let json = parse (writer.ToString())
                    Expect.equal (text "status" json) "error" "print reports failure after the turn settles"
                    Expect.equal (text "text" json) "" "unvalidated text does not become the result"
                    Expect.isFalse (fst (json.TryGetProperty "structured_output")) "no structured result"
                }

            testCaseTask "the JSON envelope can hold a validated reply at the output depth limit"
            <| fun () ->
                task {
                    use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                    use writer = new StringWriter()
                    let answer = String.replicate 64 "[" + "0" + String.replicate 64 "]"

                    let handle emit =
                        function
                        | Request.Message message ->
                            [
                                ServerFrame.Reply(
                                    message.id,
                                    HostReply.Accepted(AdmissionKind.Message, "session", "input", 1L)
                                )
                                input
                                committed "valid" answer []
                                finished
                            ]
                            |> List.iter emit
                        | Request.Run(id, RunRequest.Lookup(RunKey.Input "input")) ->
                            emit (runReply id "session" (RunStatus.Answered "valid"))
                        | _ -> failtest "unexpected request"

                    let connection, _ = scriptedPrint ignore handle
                    let output = PrintClient.RunOutput(PrintFormat.Json, writer)

                    let options =
                        { printOptions PrintFormat.Json with
                            jsonSchema = Some """{"type":"array"}"""
                        }

                    let! result = PrintClient.run options "prompt" output connection deadline.Token
                    Expect.isOk result "the output meets the depth limit"
                    output.Finish result
                    use json = JsonDocument.Parse(writer.ToString(), JsonDocumentOptions(MaxDepth = 65))
                    Expect.equal (json.RootElement.GetProperty("structured_output").GetRawText()) answer "nested arrays"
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
                        | Request.Run(id, RunRequest.Lookup(RunKey.Input "input")) ->
                            emit (runReply id "session" (RunStatus.Answered "own"))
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
                    "released without settlement"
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

                                if
                                    stage = "finished before acknowledgment"
                                    || stage = "released without settlement"
                                then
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
                            | Request.Run(id, RunRequest.Lookup(RunKey.Input "input")) ->
                                emit (
                                    runReply
                                        id
                                        "session"
                                        (if stage = "finished before acknowledgment" then
                                             RunStatus.Answered "empty"
                                         elif stage = "released without settlement" then
                                             RunStatus.Active
                                         else
                                             RunStatus.Interrupted)
                                )
                            | Request.ReadHistory(id,
                                                  {
                                                      view = HistoryReadView.RecordText(record, field, _)
                                                  }) ->
                                emit (
                                    ServerFrame.Reply(
                                        id,
                                        HostReply.History(
                                            "session",
                                            HistoryReply.RecordText
                                                {
                                                    record = record
                                                    field = field
                                                    range_start = 0L
                                                    range_end = 0L
                                                    total_bytes = 0L
                                                    complete = true
                                                    text = ""
                                                }
                                        )
                                    )
                                )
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

type private EditScenario =
    | Complete
    | Changed
    | StopAfterWrite
    | Crash

let private editTest name scenario =
    testCaseTask name
    <| fun () ->
        withHostDirectory (fun root data ->
            task {
                let work = Directory.CreateDirectory(Path.Combine(root, "work")).FullName
                let note = Path.Combine(work, "note")
                let tested = Path.Combine(work, "tested")
                File.WriteAllText(note, "before\n")

                let script =
                    [
                        1,
                        {
                            id = "inspect"
                            name = "read"
                            arguments = """{"path":"note"}"""
                        }
                        2,
                        {
                            id = "edit"
                            name = "apply_patch"
                            arguments = """{"path":"note","patch":"@@\n-before\n+after"}"""
                        }
                        if scenario = Complete then
                            3,
                            {
                                id = "verify"
                                name = "shell"
                                arguments =
                                    """{"command":"grep -qx after note && echo pass >> tested","description":"test the new contents"}"""
                            }
                    ]
                    |> Map.ofList

                use provider =
                    new MockProviderServer(script = script, reply = fun i -> $"answer-{i}")

                provider.Configure data
                let config = Config.configurationPath data
                let settings = Json.Nodes.JsonNode.Parse(File.ReadAllText config) |> nonNull

                settings["permissions"] <-
                    TestJson.node (parse """{"escalation":"ask","ask":["apply_patch"],"allow":["shell"]}""")

                if scenario = Crash || scenario = StopAfterWrite then
                    settings["hooks"] <-
                        TestJson.node (
                            parse
                                """{"post_tool_use":[{"matcher":"apply_patch","command":"touch published && sleep 15"}]}"""
                        )

                File.WriteAllText(config, settings.ToJsonString())
                use host = start data work [ "host" ]
                use _cleanup = stopHostOnExit host
                do! waitForHost host
                use store = agentStore data
                use first = new Client(data, work)
                use second = new Client(data, work)
                let! receipt = first.Message "a" "main" "inspect, edit and test"
                let session = nonNull (text "session" receipt)
                let sid = SessionId session
                let a = nonNull (text "input" receipt)

                let status input =
                    (store.LookupRun(RunKey.Input input)).Value.status

                let waiting () =
                    store.UnfinishedTasks sid
                    |> List.tryFind (fun t ->
                        match t.state with
                        | ActiveTaskState.WaitingForPermission _ -> true
                        | _ -> false)

                do! Fixtures.eventually 10. "edit permission requested" (fun () -> (waiting ()).IsSome)
                let edit = (waiting ()).Value
                Expect.equal edit.name "apply_patch" "read precedes approval"
                let (TaskId taskId) = edit.id
                let! queued = second.Message "b" "main" "follow-up"
                let b = nonNull (text "input" queued)
                Expect.equal (status b) RunStatus.Queued "the follow-up cannot overtake the edit"

                if scenario = Changed then
                    File.AppendAllText(note, "external\n")

                for id in [ "approve"; "again" ] do
                    let answer =
                        if scenario = Complete then
                            "Always allow"
                        else
                            "Approve once"

                    second.Send(Request.Answer(id, session, BackendProjection.questionId edit, answer))
                    let! reply = second.Until(hasId id)
                    Expect.equal (TestJson.operation reply = "session.answer") (id = "approve") (reply.GetRawText())

                let read input expected =
                    task {
                        do!
                            Fixtures.eventually 12. "terminal answer" (fun () ->
                                match status input with
                                | RunStatus.Answered _ -> true
                                | _ -> false)

                        let! code, result, reason =
                            command data work [ "result"; "--input"; store.StoreId + "/" + input ]

                        Expect.equal code 0 reason
                        Expect.equal (result.TrimEnd()) expected "answer belongs to the submitted input"
                    }

                if scenario = Crash || scenario = StopAfterWrite then
                    do!
                        Fixtures.eventually 10. "post-hook holds the published edit" (fun () ->
                            File.Exists(Path.Combine(work, "published")))

                    Expect.equal (File.ReadAllText note) "after\n" "publication before settlement"
                    Expect.equal (store.PendingEdits()) [ taskId, note ] "the grant owns the path"

                match scenario with
                | Complete ->
                    do! read b "answer-5"
                    do! read a "answer-4"
                    Expect.equal (File.ReadAllText note) "after\n" "one published edit"
                    Expect.equal (File.ReadAllText tested) "pass\n" "one test against the new contents"
                    Expect.equal (store.PendingEdits()) [] "settlement releases the write"

                    Expect.equal
                        (store.Tasks sid |> List.map _.name)
                        [ "read"; "apply_patch"; "shell" ]
                        "one task per tool"

                    for record in store.Tasks sid do
                        match record.state with
                        | TaskState.Done(Outcome.Returned _) -> ()
                        | state -> failtestf "%s did not succeed: %O" record.name state
                | Changed ->
                    do! read a "answer-3"
                    do! read b "answer-4"

                    match (store.Task edit.id).Value.state with
                    | TaskState.Done(Outcome.Denied reason) -> Expect.stringContains reason "changed" "stale approval"
                    | state -> failtestf "expected refusal, got %O" state

                    Expect.equal
                        (File.ReadAllText note)
                        "before\nexternal\n"
                        "the patch still matched but the revision changed"

                    Expect.equal (store.PendingEdits()) [] "no grant"
                | StopAfterWrite ->
                    second.Send(Request.Control("interrupt", ControlRequest.Cancel(session, Some a)))
                    let! _ = second.Until(hasId "interrupt")
                    do! read b "answer-3"
                    Expect.equal (status a) RunStatus.Interrupted "the client interrupted its run"

                    match (store.Task edit.id).Value.state with
                    | TaskState.Done(Outcome.Returned _) -> ()
                    | state -> failtestf "host discarded a definite result: %O" state

                    Expect.equal (store.PendingEdits()) [] "a known publication needs no reconciliation"
                    Expect.equal provider.RequestCount 3 "only the queued input continues"
                | Crash ->
                    host.Kill(true)
                    do! host.WaitForExitAsync()
                    use recovered = start data work [ "host" ]
                    use _shutdown = stopHostOnExit recovered
                    do! waitForHost recovered

                    let unknown () =
                        match (store.Task edit.id).Value.state with
                        | TaskState.Done(Outcome.Unknown _) -> ()
                        | state -> failtestf "lost result was %O" state

                    unknown ()
                    Expect.equal (status a) RunStatus.Interrupted "no fabricated success"
                    Expect.equal (status b) RunStatus.Held "no automatic follow-up"
                    let resume = [ "resume-run"; store.StoreId + "/" + b ]
                    let! refused, _, reason = command data work resume
                    Expect.notEqual refused 0 "unresolved edit blocks resume"
                    Expect.stringContains reason taskId "identify the outstanding edit"
                    Expect.equal (status b) RunStatus.Held "a refused resume preserves the held input"
                    Expect.equal provider.RequestCount 2 "no replay or test"

                    let sha =
                        Security.Cryptography.SHA256.HashData(File.ReadAllBytes note)
                        |> Convert.ToHexStringLower

                    let reconcile hash =
                        command data work [ "reconcile-edit"; taskId; hash ]

                    let! busy, _, _ = reconcile sha
                    Expect.notEqual busy 0 "offline operation only"
                    do! stopHost recovered
                    let! code, listing, errors = command data work [ "pending-edits" ]
                    Expect.equal code 0 errors
                    Expect.stringContains listing taskId "inspect outstanding writes"
                    let! wrong, _, _ = reconcile (String.replicate 64 "0")
                    Expect.notEqual wrong 0 "stale reconciliation"
                    Expect.equal (store.PendingEdits()) [ taskId, note ] "a mismatch preserves the claim"
                    let! ok, _, errors = reconcile sha
                    Expect.equal ok 0 errors
                    use reopened = start data work [ "host" ]
                    use _close = stopHostOnExit reopened
                    do! waitForHost reopened
                    let! resumed, _, errors = command data work resume
                    Expect.equal resumed 0 errors
                    do! read b "answer-3"
                    unknown ()
                    Expect.equal (status a) RunStatus.Interrupted "inspection does not change history"
                    Expect.equal (File.ReadAllText note) "after\n" "no repeated write"
                    Expect.equal provider.RequestCount 3 "only the follow-up ran"
            })

let private printProcessTests =
    testList
        "print CLI/e2e"
        [
            editTest "approved edit runs once before the test and the next client input" Complete
            editTest "approved edit rejects a changed file even when the patch still matches" Changed
            editTest "approved edit keeps its known result when interrupted during feedback" StopAfterWrite
            editTest "approved edit interrupted after publication needs offline reconciliation" Crash

            testCaseTask "print continue and resume refuse a Session already waiting or running"
            <| fun () ->
                Fixtures.withDirectory "galatea-host-" (fun root ->
                    task {
                        Directory.CreateDirectory(Path.Combine(root, "extra")) |> ignore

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

                            use _cleanup =
                                onExit (fun () ->
                                    provider.Release()
                                    stopHost host)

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

                            let! original = client.Detail "original-state" (SessionTarget.ofSelector "shared")

                            for selection in [ [ "-c" ]; [ "-r"; "shared" ] ] do
                                let! code, body, errors =
                                    command
                                        data
                                        root
                                        ("-p" :: selection
                                         @ [
                                             "--model"
                                             "changed"
                                             "--max-budget"
                                             "17"
                                             "--tools"
                                             ""
                                             "--add-dir"
                                             "extra"
                                             "do not queue"
                                         ])

                                Expect.equal code 2 errors
                                Expect.isEmpty body "refusal prints no reply"

                                Expect.stringContains
                                    errors
                                    (if busy = "waiting" then
                                         "Original approval?"
                                     else
                                         "Session is currently running")
                                    "busy Session is explained"

                            let! snapshot = client.Detail "current" (SessionTarget.ofSelector "shared")

                            Expect.equal (text "state" snapshot) busy "the interactive turn is intact"

                            Expect.equal (text "head" snapshot) (text "head" original) "no head change"

                            Expect.equal
                                (text "model" (snapshot.GetProperty "binding"))
                                (text "model" (original.GetProperty "binding"))
                                "no override"

                            Expect.isFalse (snapshot.TryGetProperty("budget_limit") |> fst) "no budget override"

                            use store = agentStore data
                            let session = store.OpenRootSessions() |> List.exactlyOne

                            Expect.contains session.settings.tools "shell" "no tool override"
                            Expect.isEmpty session.settings.extraDirs "no extra directory override"
                            Expect.isEmpty (store.Log session.id |> List.filter _.queued) "no orphaned input"
                    })

            testCaseTask "print uses a profile, tool overrides, and redirected context on a new Session"
            <| fun () ->
                withHostDirectory (fun root data ->
                    task {
                        use provider = new MockProviderServer()
                        provider.Configure data
                        use _host = stopBackgroundHostOnExit data root
                        let docs = Directory.CreateDirectory(Path.Combine(root, "docs")).FullName
                        let profiles = Directory.CreateDirectory(Path.Combine(data, "profiles"))

                        File.WriteAllText(
                            Path.Combine(profiles.FullName, "reviewer.md"),
                            "---\nname: reviewer\npermission_mode: default\nescalation: ask\ntools: [shell]\n---\nReview the proposed change."
                        )

                        let! code, body, errors =
                            commandWithInput
                                data
                                root
                                [
                                    "-p"
                                    "--output-format"
                                    "json"
                                    "--profile"
                                    "reviewer"
                                    "--tools"
                                    "read, todo"
                                    "--add-dir-ro"
                                    "docs"
                                    "review"
                                ]
                                "redirected context"

                        Expect.equal code 0 errors

                        use store = agentStore data
                        let session = store.OpenRootSessions() |> List.exactlyOne
                        let (SessionId sessionId) = session.id
                        let result = parse body
                        Expect.equal (text "session_id" result) sessionId "canonical Session ID"
                        Expect.equal (text "selector" result |> Option.ofObj) session.selector "Session selector"
                        Expect.equal (text "text" result) "Mock reply: redirected context\n\nreview" "completed reply"
                        Expect.equal session.settings.profile (Some "reviewer") "profile selected"

                        Expect.equal
                            session.settings.instructions
                            (Some "Review the proposed change.")
                            "profile prompt"

                        Expect.equal session.settings.mode PermissionMode.Default "profile permission inherited"
                        Expect.equal session.settings.escalation EscalationPolicy.Ask "profile policy inherited"
                        Expect.equal session.settings.tools (set [ "read"; "todo" ]) "CLI whitelist takes precedence"

                        Expect.equal
                            session.settings.extraDirs
                            [
                                {
                                    path = docs
                                    access = WorkspaceAccess.ReadOnly
                                }
                            ]
                            "the read-only extra directory is persisted"

                        let history = store.Path session.id
                        Expect.hasLength history 2 "the completed turn has input and output"

                        Expect.equal
                            (List.head history).body
                            (MessageBody.Input(Source.User, [ Part.Text "redirected context\n\nreview" ]))
                            "admitted input"
                    })

            testCaseTask "print sends the configured raw or appended system prompt to the provider"
            <| fun () ->
                withHostDirectory (fun root data ->
                    task {
                        let requests = ConcurrentQueue<JsonElement>()

                        use provider =
                            new MockProviderServer(observeRequest = fun request -> requests.Enqueue(request.Clone()))

                        provider.Configure data
                        File.WriteAllText(Path.Combine(data, "AGENTS.md"), "Host instructions marker.")
                        use _host = stopBackgroundHostOnExit data root

                        for flag in [ "--system-prompt"; "--append-system-prompt" ] do
                            let instructions = "CLI instructions marker."

                            let! code, body, errors =
                                command data root [ "-p"; flag; instructions; "--tools"; ""; "configured" ]

                            Expect.equal code 0 errors
                            Expect.equal body "Mock reply: configured\n" "the configured turn completes"

                            let request =
                                match requests.TryDequeue() with
                                | true, request -> request
                                | _ -> failtest "The provider did not receive the turn."

                            let system =
                                TestJson.fieldArray "input" request
                                |> List.find (fun item -> text "role" item = "developer")
                                |> TestJson.fieldArray "content"
                                |> List.exactlyOne
                                |> text "text"
                                |> nonNull

                            if flag = "--system-prompt" then
                                Expect.equal system instructions "replacement system prompt"
                            else
                                Expect.stringContains system "Host instructions marker." "normal prefix retained"
                                Expect.stringContains system instructions "CLI instructions appended"

                        use store = agentStore data
                        let sessions = store.OpenRootSessions()
                        Expect.hasLength sessions 2 "each one-shot call creates a Session"

                        for session in sessions do
                            Expect.isEmpty session.settings.tools "an empty CLI whitelist is explicit"
                    })

            testCaseTask "print continues a root in its registered worktree"
            <| fun () ->
                withHostDirectory (fun root data ->
                    task {
                        let repo = Directory.CreateDirectory(Path.Combine(root, "repo")).FullName
                        let docs = Directory.CreateDirectory(Path.Combine(root, "docs")).FullName
                        let output = Directory.CreateDirectory(Path.Combine(root, "output")).FullName
                        Galatea.GitFixture.run repo [ "init"; "-q" ]
                        File.WriteAllText(Path.Combine(repo, "base.txt"), "base checkout")
                        Galatea.GitFixture.run repo [ "add"; "base.txt" ]

                        Galatea.GitFixture.run
                            repo
                            [
                                "-c"
                                "user.name=Fixture"
                                "-c"
                                "user.email=test@example.invalid"
                                "commit"
                                "-qm"
                                "base"
                            ]

                        use provider = new MockProviderServer()
                        provider.Configure data
                        use _host = stopBackgroundHostOnExit data root

                        let! code, body, errors =
                            command
                                data
                                root
                                [
                                    "-p"
                                    "-w"
                                    "--workdir"
                                    repo
                                    "--add-dir"
                                    "output"
                                    "--add-dir-ro"
                                    docs
                                    "checkout"
                                ]

                        Expect.equal code 0 errors
                        Expect.equal body "Mock reply: checkout\n" "the worktree turn completes"

                        use store = agentStore data
                        let session = store.OpenRootSessions() |> List.exactlyOne
                        let (SessionId sessionId) = session.id

                        let assertExtraDirs expected message =
                            let persisted =
                                store.Session session.id
                                |> Option.defaultWith (fun () -> failtest "Session missing")

                            Expect.equal (Set.ofList persisted.settings.extraDirs) (Set.ofList expected) message

                        let initialExtras: ExtraDir list =
                            [
                                {
                                    path = output
                                    access = WorkspaceAccess.ReadWrite
                                }
                                {
                                    path = docs
                                    access = WorkspaceAccess.ReadOnly
                                }
                            ]

                        assertExtraDirs initialExtras "the new print Session records both grants"

                        let checkout =
                            match session.settings.workspace with
                            | Workspace.Worktree(checkout, WorkspaceAccess.ReadWrite) -> checkout
                            | other -> failtestf "Expected an owned writable worktree, got %O." other

                        Expect.notEqual checkout.path repo "dedicated checkout"

                        Expect.equal
                            (File.ReadAllText(Path.Combine(checkout.path, "base.txt")))
                            "base checkout"
                            "branch content"

                        let! code, body, errors =
                            command
                                data
                                root
                                [
                                    "-p"
                                    "-c"
                                    "--workdir"
                                    checkout.path
                                    "--output-format"
                                    "json"
                                    "print continue"
                                ]

                        Expect.equal code 0 errors
                        let result = parse body
                        Expect.equal (text "session_id" result) sessionId "print continues the original Session"
                        Expect.equal (text "text" result) "Mock reply: print continue" "print completes"
                        assertExtraDirs initialExtras "omitting both flags preserves the saved grants"

                        let! code, body, errors =
                            command
                                data
                                root
                                [
                                    "-p"
                                    "-r"
                                    sessionId
                                    "--workdir"
                                    checkout.path
                                    "--add-dir"
                                    "docs"
                                    "resume"
                                ]

                        Expect.equal code 0 errors

                        Expect.equal
                            body
                            "Mock reply: resume\n"
                            "binding to the current checkout preserves the worktree"

                        assertExtraDirs
                            [
                                {
                                    path = docs
                                    access = WorkspaceAccess.ReadWrite
                                }
                            ]
                            "print resume replaces all grants"

                        let! code, body, errors =
                            command
                                data
                                root
                                [
                                    "-p"
                                    "-c"
                                    "--workdir"
                                    checkout.path
                                    "--output-format"
                                    "json"
                                    "--add-dir-ro"
                                    "output"
                                    "replace grants"
                                ]

                        Expect.equal code 0 errors
                        let result = parse body
                        Expect.equal (text "session_id" result) sessionId "continues the original Session"
                        Expect.equal (text "text" result) "Mock reply: replace grants" "print completes"

                        assertExtraDirs
                            [
                                {
                                    path = output
                                    access = WorkspaceAccess.ReadOnly
                                }
                            ]
                            "print continue replaces all grants"

                        let continued = store.OpenRootSessions() |> List.exactlyOne
                        Expect.equal continued.id session.id "the same root remains open"

                        Expect.equal
                            continued.settings.workspace
                            session.settings.workspace
                            "worktree workspace retained"

                        Expect.equal continued.settings.tools session.settings.tools "tools retained"

                        let entry = store.ListWorktrees() |> List.exactlyOne
                        Expect.equal entry.reference checkout "registered checkout"
                        Expect.equal entry.ownerSession (Some session.id) "root ownership"
                        Expect.equal entry.state WorktreeState.Active "checkout remains active"
                    })

            testCaseTask "print starts the shared host and supports text JSON NDJSON continue and resume"
            <| fun () ->
                withHostDirectory (fun root data ->
                    task {
                        let other = Directory.CreateDirectory(Path.Combine(root, "other")).FullName
                        use provider = new MockProviderServer()
                        provider.Configure data

                        use _cleanup =
                            onExit (fun () ->
                                task {
                                    let! code, _, errors = command data root [ "stop" ]
                                    Expect.equal code 0 errors
                                })

                        let! code, body, errors = commandWithInput data root [ "-p"; "question" ] "guide"

                        Expect.equal code 0 errors

                        Expect.equal body "Mock reply: guide\n\nquestion\n" "combined input and streamed text"

                        let! code, body, errors =
                            command
                                data
                                root
                                [ "--print"; "--output-format"; "json"; "--max-budget"; "1000"; "remember" ]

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
                                [ "-p"; "-c"; "--workdir"; alias; "--output-format"; "json"; "continue" ]

                        Expect.equal code 0 errors

                        Expect.equal (text "session_id" (parse body)) id "newest matching canonical directory"

                        Expect.equal ((parse body).GetProperty("tokens_charged").GetInt64()) 40L "same root spend"

                        let! code, body, errors =
                            commandWithInput
                                data
                                other
                                [ "-p"; "--resume"; selector; "--output-format"; "stream-json"; "--tools"; "" ]
                                "resume stdin"

                        Expect.equal code 0 errors

                        let events =
                            body.Split('\n', StringSplitOptions.RemoveEmptyEntries) |> Array.map parse

                        let kinds = events |> Array.map (TestJson.operation)

                        for kind in [ "session.message"; "session.delta"; "session.detail"; "turn_finished" ] do
                            Expect.contains kinds kind "stream uses canonical notifications"

                        Expect.equal (text "session" events[0]) id "receipt names the explicitly resumed Session"

                        let finished = Array.last events

                        Expect.equal (TestJson.operation finished) "turn_finished" "last notification settles the turn"

                        Expect.equal (text "input" finished) (text "input" events[0]) "the receipt matches"

                        use store = agentStore data

                        let resumed =
                            store.Session(SessionId id)
                            |> Option.defaultWith (fun () -> failtest "Session missing")

                        Expect.isEmpty
                            resumed.settings.tools
                            "resume applies the tool override to the original Session"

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

            testCaseTask "print validates structured JSON after one Host correction"
            <| fun () ->
                task {
                    for finalReply, expectedCode in [ """{"answer":"ready"}""", 0; """{"answer":123}""", 2 ] do
                        do!
                            withHostDirectory (fun root data ->
                                task {
                                    use provider =
                                        new MockProviderServer(
                                            reply = (fun step -> if step = 1 then "invalid JSON" else finalReply)
                                        )

                                    provider.Configure data
                                    use _host = stopBackgroundHostOnExit data root

                                    let! code, body, errors =
                                        command
                                            data
                                            root
                                            [
                                                "-p"
                                                "--output-format"
                                                "json"
                                                "--json-schema"
                                                answerSchema
                                                "Provide an answer."
                                            ]

                                    Expect.equal code expectedCode errors
                                    Expect.equal provider.RequestCount 2 "the Host made exactly one correction attempt"

                                    use store = agentStore data
                                    let session = store.OpenRootSessions() |> List.exactlyOne
                                    let (SessionId sessionId) = session.id
                                    let json = parse body
                                    Expect.equal (text "session_id" json) sessionId "one Session for both attempts"

                                    Expect.equal
                                        (json.GetProperty("tokens_charged").GetInt64())
                                        40L
                                        "both attempts are charged"

                                    let bodies = store.Path session.id |> List.map _.body

                                    let corrections =
                                        bodies
                                        |> List.choose (function
                                            | MessageBody.Input(Source.System "json-schema", [ Part.Text text ]) ->
                                                Some text
                                            | _ -> None)

                                    Expect.hasLength corrections 1 "only one system correction is persisted"

                                    let answers =
                                        bodies
                                        |> List.choose (function
                                            | MessageBody.Assistant turn -> Some turn.parts
                                            | _ -> None)

                                    if expectedCode = 0 then
                                        Expect.equal (text "status" json) "ok" body

                                        Expect.equal
                                            (text "text" json)
                                            finalReply
                                            "the envelope contains the corrected text"

                                        Expect.equal
                                            (json.GetProperty("error").ValueKind)
                                            JsonValueKind.Null
                                            "no error"

                                        Expect.equal
                                            (text "answer" (json.GetProperty "structured_output"))
                                            "ready"
                                            "parsed output"

                                        Expect.equal
                                            answers
                                            [ [ Part.Text finalReply ] ]
                                            "only the valid reply is committed"
                                    else
                                        Expect.equal (text "status" json) "error" body
                                        let diagnostic = text "error" json |> nonNull

                                        Expect.stringContains
                                            diagnostic
                                            "invalid structured output"
                                            "structured failure"

                                        Expect.stringContains
                                            diagnostic
                                            "answer"
                                            "schema error names the invalid field"

                                        Expect.stringContains errors diagnostic "stderr reports the failure"

                                        Expect.isFalse
                                            (fst (json.TryGetProperty "structured_output"))
                                            "no structured result on failure"

                                        Expect.isEmpty answers "invalid replies do not become assistant messages"
                                })
                }

            testCaseTask "structured stream-json delivers the entire validated reply"
            <| fun () ->
                withHostDirectory (fun root data ->
                    task {
                        let prefix = "{\"answer\":\""

                        let answer =
                            prefix
                            + String.replicate (4_095 - prefix.Length) "x"
                            + "😀"
                            + String.replicate 4_096 "y"
                            + "\"}"

                        use provider =
                            new MockProviderServer(reply = (fun step -> if step = 1 then "invalid JSON" else answer))

                        provider.Configure data
                        use _host = stopBackgroundHostOnExit data root

                        let! code, body, errors =
                            command
                                data
                                root
                                [
                                    "-p"
                                    "--output-format"
                                    "stream-json"
                                    "--json-schema"
                                    answerSchema
                                    "Answer."
                                ]

                        Expect.equal code 0 errors
                        Expect.equal provider.RequestCount 2 "the Host corrected the first reply"

                        let events =
                            body.Split('\n', StringSplitOptions.RemoveEmptyEntries) |> Array.map parse

                        let streamed =
                            events
                            |> Array.filter (fun event -> TestJson.operation event = "session.delta")
                            |> Array.map (text "text" >> nonNull)
                            |> String.concat ""

                        Expect.equal streamed answer "the stream carries only the full validated answer"
                        Expect.equal (TestJson.operation (Array.last events)) "turn_finished" "the same turn settles"
                    })

            testCaseTask "retained result survives fork deletion compaction rewind and interrupted backup and restore"
            <| fun () ->
                withHostDirectory (fun root data ->
                    task {
                        let work = Directory.CreateDirectory(Path.Combine(root, "work")).FullName
                        let archive = Path.Combine(root, "archive")
                        let target = Directory.CreateDirectory(Path.Combine(root, "restored")).FullName
                        let answer = String.replicate 5000 "a🌐"

                        use provider =
                            new MockProviderServer(reply = fun i -> if i = 1 then answer else "summary")

                        provider.Configure data

                        let run home args =
                            task {
                                let! code, output, errors = command home work args
                                Expect.equal code 0 errors
                                return output.TrimEnd()
                            }

                        let! original, input, fork =
                            task {
                                use host = start data work [ "host" ]
                                use _stop = stopHostOnExit host
                                do! waitForHost host
                                use store = agentStore data
                                use client = new Client(data, work)
                                let! receipt = client.Message "kept" "source" "original question"
                                let session = nonNull (text "session" receipt)
                                let input = nonNull (text "input" receipt)
                                let key = store.StoreId + "/kept"

                                let checkAnswer () =
                                    task {
                                        let! result = run data [ "result"; key ]
                                        Expect.equal result answer "all UTF-8 pages belong to the same receipt"
                                    }

                                do!
                                    Fixtures.eventually 10. "original answer" (fun () ->
                                        match store.LookupRun(RunKey.Input input) with
                                        | Some { status = RunStatus.Answered _ } -> true
                                        | _ -> false)

                                let request id op message =
                                    task {
                                        client.Send message
                                        let! reply = client.Until(hasId id)
                                        Expect.equal (TestJson.operation reply) op (reply.GetRawText())
                                    }

                                let control id action =
                                    request id "session.control" (Request.Control(id, action))

                                do! control "fork" (ControlRequest.Fork(session, "copy", None))
                                let fork = SessionTarget.ofSelector "copy"
                                let sid = SessionId fork
                                let before = store.Path sid |> List.head |> _.id |> BackendProjection.messageText
                                do! request "delete" "session.delete" (Request.DeleteSession("delete", session, true))
                                do! checkAnswer ()
                                do! control "compact" (ControlRequest.Compact(fork, None))

                                do!
                                    Fixtures.eventually 10. "summary installed" (fun () ->
                                        match store.Head sid with
                                        | Some { body = MessageBody.Summary _ } -> true
                                        | _ -> false)

                                do! checkAnswer ()
                                do! control "rewind" (ControlRequest.Rewind(fork, before))
                                Expect.isNone (store.Head sid) "the reply is no longer on the active branch"
                                do! checkAnswer ()
                                Expect.equal provider.RequestCount 2 "reads never prompt the provider"
                                return key, input, fork
                            }

                        let files = Path.Combine(Config.storeDirectory data, "sessions", fork, "files")
                        Directory.CreateDirectory files |> ignore
                        // Give the parent time to observe the private stage without relying on a fixed sleep.
                        for i in 1..512 do
                            File.WriteAllText(Path.Combine(files, string i), "retained")

                        let interrupt home args parent destination =
                            task {
                                use copy = start home work args
                                use _cleanup = killProcessOnExit copy
                                copy.StandardInput.Close()
                                let clock = Stopwatch.StartNew()

                                let staging () =
                                    Directory.GetDirectories(parent, ".galatea-copy-*")
                                    |> Array.exists (fun dir ->
                                        File.Exists(Path.Combine(dir, "store", "galatea.sqlite")))

                                while not copy.HasExited
                                      && clock.Elapsed < TimeSpan.FromSeconds 8.
                                      && not (staging ()) do
                                    do! Task.Delay 1

                                Expect.isTrue (staging ()) "database copied before interrupting file staging"
                                copy.Kill(true)
                                do! copy.WaitForExitAsync()
                                Expect.isFalse (Directory.Exists destination) "no partial publication"
                            }

                        let backup = [ "backup"; archive ]
                        do! interrupt data backup root archive
                        let! _ = run data backup
                        let manifest = Path.Combine(archive, "manifest.sha256")
                        let frozen = File.ReadAllBytes manifest
                        let restore = [ "restore"; archive ]
                        do! interrupt target restore target (Config.storeDirectory target)
                        let! _ = run target restore
                        Expect.equal (File.ReadAllBytes manifest) frozen "restore never changes the backup"

                        let storeId =
                            use restored = agentStore target

                            Expect.equal
                                (File.ReadAllText(
                                    Path.Combine(restored.SessionDirectory(SessionId fork), "files", "512")
                                ))
                                "retained"
                                "all staged files"

                            restored.StoreId

                        do!
                            task {
                                use reopened = start target work [ "host" ]
                                use _close = stopHostOnExit reopened
                                do! waitForHost reopened
                                let! stale, _, _ = command target work [ "result"; original ]
                                Expect.notEqual stale 0 "old identity rejected"
                                let! result = run target [ "result"; "--input"; storeId + "/" + input ]
                                Expect.equal result answer "restored receipt resolves without a configured model"
                            }

                        provider.Configure target
                        use configured = start target work [ "host" ]
                        use _stopConfigured = stopHostOnExit configured
                        do! waitForHost configured
                        let prompt = [ "-p"; "-r"; fork ]
                        let! denied, _, _ = command target work (prompt @ [ "blocked" ])
                        Expect.notEqual denied 0 "even a configured default requires explicit selection"
                        Expect.equal provider.RequestCount 2 "no provider calls before binding"

                        let! rebound =
                            run target (prompt @ [ "--provider"; "mock"; "--workdir"; work; "retry" ])

                        Expect.equal rebound "summary" "select a new provider and workspace on the restored fork"
                        Expect.equal provider.RequestCount 3 "one request after binding"
                        use bound = agentStore target
                        let selected = (bound.RequireSession(SessionId fork)).settings
                        Expect.isSome selected.providerProfile "provider persisted"

                        Expect.equal
                            selected.workspace
                            (Workspace.Dir(work, WorkspaceAccess.ReadWrite))
                            "new workspace"
                    })

            testCaseTask "a stalled history reader cannot block a second client or lose its result"
            <| fun () ->
                withHostDirectory (fun root data ->
                    task {
                        let large = String('\001', HistoryRange.maxBytes)

                        use provider =
                            new MockProviderServer(reply = fun i -> if i = 1 then large else "available")

                        provider.Configure data
                        use host = start data root [ "host" ]
                        use _stop = stopHostOnExit host
                        do! waitForHost host
                        use store = agentStore data
                        use client = new Client(data, root)
                        let! receipt = client.Message "first" "busy" "large reply"
                        let session = nonNull (text "session" receipt)
                        let input = nonNull (text "input" receipt)

                        let answer () =
                            match store.LookupRun(RunKey.Input input) with
                            | Some { status = RunStatus.Answered answer } -> Some answer
                            | _ -> None

                        do! Fixtures.eventually 10. "large reply settled" (fun () -> (answer ()).IsSome)
                        let record = RecordId.create (answer ()).Value

                        let view =
                            HistoryReadView.RecordText(
                                record,
                                RecordField.Text,
                                {
                                    offset = 0L
                                    maximumBytes = HistoryRange.maxBytes
                                }
                            )

                        use slow =
                            new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

                        slow.Connect(UnixDomainSocketEndPoint(Fixtures.sharedSocketPath data))
                        slow.SendTimeout <- 500
                        use stream = new NetworkStream(slow)

                        let requests =
                            [
                                for i in 1..130 ->
                                    ClientProtocol.encode (
                                        Request.ReadHistory(string i, { session = session; view = view })
                                    )
                            ]
                            |> String.concat "\n"

                        stream.Write(Encoding.UTF8.GetBytes(requests + "\n"))
                        do! Fixtures.eventually 5. "reader leaves bytes undrained" (fun () -> slow.Available > 0)
                        let! next = client.Message "next" "busy" "follow-up"
                        let key = store.StoreId + "/" + nonNull (text "input" next)

                        do!
                            Fixtures.eventually 5. "other client completed" (fun () ->
                                match store.LookupRun(RunKey.Command "next") with
                                | Some { status = RunStatus.Answered _ } -> true
                                | _ -> false)

                        let! code, body, errors = command data root [ "result"; "--input"; key ]
                        Expect.equal code 0 errors
                        Expect.equal (body.TrimEnd()) "available" "independent client"

                        do!
                            Fixtures.eventually 6. "only the over-budget connection closes" (fun () ->
                                try
                                    slow.Send([| 10uy |]) = 0
                                with
                                | :? SocketException as e when e.SocketErrorCode = SocketError.TimedOut -> false
                                | :? SocketException -> true)

                        let! code, result, errors =
                            command data root [ "result"; "--input"; store.StoreId + "/" + input ]

                        Expect.equal code 0 errors
                        Expect.equal (result.TrimEnd('\n')) large "the original answer remains readable"
                    })

            testCaseTask "a script can replay a scoped submission and read the same answer after a hard restart"
            <| fun () ->
                withHostDirectory (fun root data ->
                    task {
                        use provider = new MockProviderServer()
                        provider.Configure data
                        use host = start data root [ "host" ]
                        use _cleanup = stopHostOnExit host
                        do! waitForHost host

                        let run args =
                            task {
                                let! code, body, errors = command data root args
                                Expect.equal code 0 errors
                                return body.TrimEnd()
                            }

                        let! key = run [ "new-command" ]
                        let args = [ "-p"; "--command-id"; key; "only once" ]
                        use store = agentStore data
                        let commandId = key.Split('/') |> Array.last

                        let lookup () =
                            store.LookupRun(RunKey.Command commandId)
                        // Stall the accepting transaction after the host reads the prompt. The receipt cannot exist yet.
                        let database = Path.Combine(store.Directory, "galatea.sqlite")

                        use writer =
                            new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={database};Pooling=False")

                        writer.Open()
                        use gate = writer.BeginTransaction()
                        use submitter = start data root args
                        use _ensureExit = killProcessOnExit submitter
                        submitter.StandardInput.Close()
                        let staging = Path.Combine(store.Directory, "sessions", ".staging")

                        do!
                            Fixtures.eventually 5. "host is staging the submitted root" (fun () ->
                                Directory.Exists staging && Directory.GetDirectories(staging).Length > 0)

                        Expect.isNone (lookup ()) "no committed input before the client dies"
                        submitter.Kill(true)
                        do! submitter.WaitForExitAsync()
                        gate.Rollback()

                        do!
                            Fixtures.eventually 10. "disconnected submission commits once" (fun () ->
                                match lookup () with
                                | Some { status = RunStatus.Answered _ } -> true
                                | _ -> false)

                        let! first = run [ "result"; key ]
                        Expect.equal first "Mock reply: only once" "final answer after losing the admission reply"
                        let! replay = run args
                        Expect.equal replay first "the replay receives no new turn events"
                        let! code, _, _ = command data root [ "-p"; "--command-id"; key; "changed" ]
                        Expect.notEqual code 0 "intent mismatch"
                        let! later = run [ "-p"; "--continue"; "later" ]
                        Expect.equal later "Mock reply: later" "follow-up in the same session"

                        host.Kill(true)
                        do! host.WaitForExitAsync()
                        use restarted = start data root [ "host" ]
                        use _stop = stopHostOnExit restarted
                        do! waitForHost restarted
                        let! answer = run [ "result"; key ]
                        Expect.equal answer first "the original answer survives both the later turn and restart"
                        Expect.equal provider.RequestCount 2 "neither replay nor lookup dispatches work"
                    })

            testCaseTask "a host crash interrupts active work and holds the next input until explicit resume"
            <| fun () ->
                withHostDirectory (fun root data ->
                    task {
                        use provider = new MockProviderServer()
                        provider.Configure data
                        use host = start data root [ "host" ]

                        use _cleanup =
                            onExit (fun () ->
                                provider.Release()
                                stopHost host)

                        do! waitForHost host
                        use store = agentStore data
                        let scoped id = store.StoreId + "/" + id
                        let selector = "recover"
                        let session = SessionTarget.ofSelector selector

                        let! queued =
                            task {
                                use submitting = new Client(data, root)

                                let setup =
                                    { SessionSetup.empty with
                                        workdir = Some(AbsolutePath.create root)
                                    }
                                // Drop the admission reply and all completion events at this client.
                                submitting.Send(
                                    Request.Message
                                        {
                                            id = "socket-1"
                                            command =
                                                Some
                                                    {
                                                        storeId = store.StoreId
                                                        commandId = "first"
                                                    }
                                            text = "hold-response"
                                            attachments = []
                                            non_interactive = false
                                            context_only = false
                                            json_schema = None
                                            admission = MessageAdmission.Default
                                            target = MessageTarget.Selector(selector, setup)
                                        }
                                )

                                do! provider.Entered.WaitAsync(TimeSpan.FromSeconds 5.)
                                use other = new Client(data, root)
                                return! other.Message "second" selector "waiting"
                            }

                        let second = text "input" queued |> nonNull
                        host.Kill(true)
                        do! host.WaitForExitAsync()
                        provider.Release()

                        for _ in 1..2 do
                            use reopened = start data root [ "host" ]
                            use _stop = stopHostOnExit reopened
                            do! waitForHost reopened
                            let! interrupted, body, reason = command data root [ "result"; scoped "first" ]
                            Expect.notEqual interrupted 0 "active run interrupted"
                            Expect.equal body "" "no partial answer"
                            Expect.stringContains reason "interrupted" "durable interruption"
                            let! held, _, message = command data root [ "result"; "--input"; scoped second ]
                            Expect.notEqual held 0 "held run not complete"
                            Expect.stringContains message "resume-run" "explicit resumption available"
                            Expect.equal provider.RequestCount 1 "no automatic replay"

                        use resumed = start data root [ "host" ]
                        use _stop = stopHostOnExit resumed
                        do! waitForHost resumed
                        let! code, _, errors = command data root [ "resume-run"; scoped second ]
                        Expect.equal code 0 errors

                        do!
                            Fixtures.eventually 10. "held input completed" (fun () ->
                                match store.LookupRun(RunKey.Input second) with
                                | Some {
                                           status = RunStatus.Answered _
                                           sessionId = target
                                           attempts = 1L
                                       } -> target = session
                                | _ -> false)

                        let! read, result, errors = command data root [ "result"; scoped "second" ]
                        Expect.equal read 0 errors
                        Expect.equal (result.TrimEnd()) "Mock reply: waiting" "second result"
                        Expect.equal provider.RequestCount 2 "only the resumed run dispatched"
                    })

            testCaseTask "print ends at its own receipt while another client queues work on the real Host"
            <| fun () ->
                withHostDirectory (fun root data ->
                    task {
                        use provider = new MockProviderServer()
                        provider.Configure data
                        use host = start data root [ "host" ]

                        use _cleanup =
                            onExit (fun () ->
                                provider.Release()
                                stopHost host)

                        do! waitForHost host

                        let printing =
                            command data root [ "-p"; "--output-format"; "stream-json"; "hold-response" ]

                        do! provider.Entered.WaitAsync(TimeSpan.FromSeconds 5.)
                        use store = agentStore data
                        let session = store.OpenRootSessions() |> List.exactlyOne
                        let (SessionId sessionId) = session.id
                        use other = new Client(data, root)

                        other.Send(Request.Subscribe("subscribe", Some sessionId))

                        let! _ = other.Until(hasId "subscribe")

                        other.Send(
                            Request.Message
                                {
                                    id = "ordinary"
                                    text = "other client's prompt"
                                    attachments = []
                                    non_interactive = false
                                    context_only = false
                                    json_schema = None
                                    command = None
                                    admission = MessageAdmission.Default
                                    target = MessageTarget.Session sessionId
                                }
                        )

                        let! queued = other.Until(hasId "ordinary")

                        Expect.equal (TestJson.operation queued) "session.message" "ordinary input is queued"

                        let inQueue =
                            store.Log session.id
                            |> List.exists (fun item ->
                                item.queued
                                && item.message.body =
                                    MessageBody.Input(Source.User, [ Part.Text "other client's prompt" ]))

                        Expect.isTrue inQueue "the ordinary input has not attached"
                        Expect.equal provider.RequestCount 1 "only print has entered the model"
                        provider.Release()
                        let! code, body, errors = printing
                        Expect.equal code 0 errors

                        let events =
                            body.Split('\n', StringSplitOptions.RemoveEmptyEntries) |> Array.map parse

                        let receipt = text "input" events[0]
                        let finished = Array.last events

                        Expect.equal (TestJson.operation finished) "turn_finished" "printed event boundary"

                        Expect.equal (text "input" finished) receipt "matching print receipt"

                        let replies =
                            events
                            |> Array.filter (fun event -> TestJson.operation event = "session.delta")
                            |> Array.map (text "text")

                        Expect.sequenceEqual replies [ "Mock reply: hold-response" ] "only the print reply"

                        let! _ =
                            other.Until(fun event ->
                                TestJson.operation event = "turn_finished" && text "input" event = receipt)

                        let! later = other.Until(fun event -> TestJson.operation event = "session.delta")

                        Expect.equal
                            (text "text" later)
                            "Mock reply: other client's prompt"
                            "the queued client runs next"

                        do!
                            Fixtures.eventually 15. "the other reply is durable" (fun () ->
                                match store.Head session.id with
                                | Some { body = MessageBody.Assistant turn } ->
                                    turn.parts = [ Part.Text "Mock reply: other client's prompt" ]
                                | _ -> false)
                    })

            testCaseTask "print falls back to committed text when the provider emits no deltas"
            <| fun () ->
                withHostDirectory (fun root data ->
                    task {
                        use provider = new MockProviderServer(emitDeltas = false)
                        provider.Configure data
                        use host = start data root [ "host" ]

                        use _shutdown = stopHostOnExit host

                        do! waitForHost host
                        let prompt = "UTF-8 " + String.replicate 8000 "你好"
                        let! code, body, errors = commandWithInput data root [ "--print" ] prompt
                        Expect.equal code 0 errors

                        Expect.equal
                            body
                            ("Mock reply: " + prompt + "\n")
                            "reads the full committed text beyond its preview"
                    })

            testCaseTask "print resumes an interactive Session without prompting or changing its escalation policy"
            <| fun () ->
                Fixtures.withDirectory "galatea-host-" (fun root ->
                    task {
                        let shell = """{"command":"printf blocked > outside","network":true}"""

                        for policy, name, args in
                            [
                                EscalationPolicy.Auto, "shell", shell
                                EscalationPolicy.Ask, "shell", shell
                                EscalationPolicy.Ask, "ask_user", """{"question":"Continue processing?"}"""
                            ] do
                            let data = Directory.CreateDirectory(Path.Combine(root, policy.key + name)).FullName

                            let work =
                                Directory.CreateDirectory(Path.Combine(root, "work-" + policy.key + name)).FullName

                            let schemas = ConcurrentQueue<bool>()

                            use provider =
                                new MockProviderServer(
                                    toolCallAt = 2,
                                    toolCall =
                                        {
                                            id = "gate"
                                            name = name
                                            arguments = args
                                        },
                                    observeRequest =
                                        (fun request ->
                                            match request.TryGetProperty "tools" with
                                            | true, tools when tools.GetArrayLength() > 0 ->
                                                schemas.Enqueue(
                                                    tools.EnumerateArray()
                                                    |> Seq.exists (fun tool -> text "name" tool = "ask_user")
                                                )
                                            | _ -> ())
                                )

                            File.WriteAllText(
                                Config.configurationPath data,
                                TestJson.text (
                                    TestJson.objectValue
                                        [
                                            "providers", box provider.Providers
                                            "model", box provider.ModelConfig
                                            "permissions", box (TestJson.objectValue [ "escalation", box policy.key ])
                                        ]
                                )
                            )

                            use host = start data work [ "host" ]
                            use _shutdown = stopHostOnExit host
                            do! waitForHost host
                            use client = new Client(data, work)
                            let! _ = client.Message "initial" "shared" "interactive"
                            use store = agentStore data
                            let session = store.OpenRootSessions() |> List.exactlyOne
                            do! Fixtures.eventually 15. "interactive reply" (fun () -> answered store session)
                            Expect.equal session.settings.escalation policy "interactive binding"
                            Expect.equal (schemas.ToArray()) [| true |] "interactive schema"

                            let! code, body, errors = command data work [ "-p"; "-r"; "shared"; "gate" ]
                            Expect.equal code 0 (errors + body)
                            let record = store.Tasks session.id |> List.exactlyOne

                            match record.state with
                            | TaskState.Done(Outcome.Denied reason) ->
                                Expect.stringContains reason "Non-interactive" "no suspension"
                            | state -> failtestf "Expected a denied call, got %O" state

                            Expect.equal
                                (store.Session session.id).Value.settings.escalation
                                policy
                                "unchanged binding"

                            Expect.equal (schemas.ToArray()) [| true; false; false |] "print omits ask_user throughout"
                            Expect.isFalse (File.Exists(Path.Combine(work, "outside"))) "approval did not run"
                            let! _ = client.Message "followup" "shared" "interactive again"
                            do! Fixtures.eventually 15. "interactive schema restored" (fun () -> schemas.Count = 4)
                            Expect.isTrue (schemas.ToArray()[3]) "override ends with the print turn"

                            let isolated =
                                store.Log session.id |> List.filter _.nonInteractive |> List.exactlyOne

                            Expect.equal
                                isolated.message.body
                                (MessageBody.Input(Source.User, [ Part.Text "gate" ]))
                                "only print is non-interactive"
                    })

            testCaseTask "SIGTERM cancels a live print turn and leaves the host available"
            <| fun () ->
                withHostDirectory (fun root data ->
                    task {
                        use provider = new MockProviderServer()
                        provider.Configure data
                        use host = start data root [ "host" ]

                        use _shutdown = stopHostOnExit host

                        do! waitForHost host
                        use client = new Client(data, root)

                        use child =
                            start data root [ "-p"; "--output-format"; "stream-json"; "hold-response" ]

                        child.StandardInput.Close()
                        let errors = child.StandardError.ReadToEndAsync()

                        let waitForState expected session =
                            client.Until(fun event ->
                                if TestJson.operation event = "session.updated" then
                                    let summary = (TestJson.payload event).GetProperty "summary"

                                    text "state" summary = expected && text "session" summary = session
                                else
                                    false)

                        use _cleanup =
                            onExit (fun () ->
                                provider.Release()
                                stopHost child)

                        do! provider.Entered.WaitAsync(TimeSpan.FromSeconds 10.)

                        use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

                        let! line = child.StandardOutput.ReadLineAsync deadline.Token

                        let session =
                            match ClientProtocol.readFrame ClientLimits.maxObjectUtf8Bytes (nonNull line) with
                            | Ok(ServerFrame.Reply(_, HostReply.Accepted(_, session, _, _))) -> session
                            | other -> failtestf "Expected the print receipt, got %O" other

                        let! _ = waitForState "running" session

                        Expect.equal (kill (child.Id, 15)) 0 "signal sent to the print client"

                        do! Galatea.TestSupport.TestWait.Exit child
                        let! errors = errors
                        Expect.equal child.ExitCode 2 errors

                        Expect.stringContains errors "interrupted" "signal diagnostic"

                        let! _ = waitForState "idle" session

                        Expect.isFalse host.HasExited "shared host stays up"
                    })
        ]

let private namedSessionProcessTests =
    testCaseTask "named print Sessions fork through continue and resume without changing their sources"
    <| fun () ->
        withHostDirectory (fun root data ->
            task {
                let continueWork =
                    Directory.CreateDirectory(Path.Combine(root, "continue")).FullName

                use provider = new MockProviderServer()
                provider.Configure data
                use host = start data root [ "host" ]
                use _shutdown = stopHostOnExit host
                do! waitForHost host

                let submit work arguments =
                    task {
                        let! code, body, errors =
                            command data work ("-p" :: "--output-format" :: "json" :: arguments)

                        Expect.equal code 0 errors
                        let receipt = parse body
                        return SessionId(nonNull (text "session_id" receipt)), nonNull (text "selector" receipt)
                    }

                let! resumeSource, resumeSelector =
                    submit root [ "-n"; "Original resume"; "source resume" ]

                let! continueSource, _ =
                    submit continueWork [ "--name"; "Original continue"; "source continue" ]

                use store = agentStore data

                let session id =
                    store.Session id
                    |> Option.defaultWith (fun () -> failtestf "Missing Session %O" id)

                for work, source, originalTitle, selection, title in
                    [
                        root, resumeSource, "Original resume", [ "--resume"; resumeSelector ], "Resume branch"
                        continueWork, continueSource, "Original continue", [ "--continue" ], "Continue branch"
                    ] do
                    let history = store.Path source
                    Expect.equal (session source).title (Some originalTitle) "print sets the Session title"
                    let! fork, _ = submit work (selection @ [ "--fork"; "--name"; title; "fork prompt" ])

                    Expect.notEqual fork source "the command targets a distinct Session"
                    Expect.equal (session fork).title (Some title) "title is applied to the new Session"
                    Expect.equal (store.Path source) history "the source's active path is unchanged"

                    let forkHistory = store.Path fork
                    Expect.hasLength forkHistory (history.Length + 2) "fork adds a user input and assistant reply"

                    Expect.equal
                        (forkHistory |> List.take history.Length |> List.map _.body)
                        (history |> List.map _.body)
                        "fork begins with the source conversation"

                    match (List.last forkHistory).body with
                    | MessageBody.Assistant turn ->
                        Expect.equal turn.parts [ Part.Text "Mock reply: fork prompt" ] "the fork receives the reply"
                    | body -> failtestf "Expected a fork reply, got %O" body
            })

let private rejectedForkProcessTest =
    testCaseTask "headless admission refusal removes only the new fork"
    <| fun () ->
        withHostDirectory (fun root data ->
            task {
                use provider = new MockProviderServer()
                provider.Configure data
                use host = start data root [ "host" ]
                use _shutdown = stopHostOnExit host
                do! waitForHost host

                let! code, body, errors =
                    command data root [ "-p"; "--name"; "Original"; "--output-format"; "json"; "source" ]

                Expect.equal code 0 errors
                let receipt = parse body
                let source = SessionId(nonNull (text "session_id" receipt))
                let selector = nonNull (text "selector" receipt)
                use store = agentStore data
                let original = store.Session source
                let history = store.Path source

                let! code, body, errors =
                    command
                        data
                        root
                        [
                            "-p"
                            "--resume"
                            selector
                            "--fork"
                            "--name"
                            "Rejected fork"
                            "--provider"
                            "missing"
                            "rejected prompt"
                        ]

                Expect.equal code 2 errors
                Expect.stringContains errors "must name a configured provider" "the original host refusal is reported"
                Expect.isEmpty body "the rejected prompt produces no reply"
                Expect.equal (store.Sessions() |> List.map _.id) [ source ] "the new fork is gone"
                Expect.equal (store.Session source) original "the source Session is unchanged"
                Expect.equal (store.Path source) history "the source history is unchanged"

                Expect.equal provider.RequestCount 1 "only the source reached the provider"
            })

let private suspendedRetirementTest =
    testCaseTask "host shutdown releases retired MCP mounts held by a suspended permission turn"
    <| fun () ->
        withHostDirectory (fun root data ->
            task {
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
                                "permissions", box ((TestJson.objectValue [ "escalation", box ("ask") ]))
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

                use _shutdown = stopHostOnExit host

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

                client.Send(Request.Settings("retire", SettingsRequest.Reload))

                let! reply = client.Until(hasId "retire")
                Expect.equal (TestJson.operation reply) "settings" (reply.GetRawText())

                Expect.isTrue (alive pid && alive childPid) "the suspended turn holds the retired mount"

                Expect.equal (kill (host.Id, 15)) 0 "request host shutdown"
                let! exited = Galatea.TestSupport.TestWait.ForExit(host, 4000)
                Expect.isTrue exited "shutdown completes before the retirement timeout"
                Expect.equal host.ExitCode 0 "shutdown succeeds"

                do!
                    Fixtures.eventually 15. "the retired MCP process group was reaped" (fun () ->
                        not (alive pid || alive childPid))
            })

let private forcedRetirementTest =
    testCaseTask "ToolSet closes retired MCP processes at shutdown even if their drain never completes"
    <| fun () ->
        Fixtures.withDirectory "galatea-host-" (fun root ->
            task {
                let pidFile = Path.Combine(root, "retired.pid")
                let childPidFile = Path.Combine(root, "retired-child.pid")
                let script = Path.Combine(root, "mcp.sh")
                File.WriteAllText(script, mcpFixtureScript)

                let sandbox = Sandbox.requireLinux Some "" root |> Result.defaultWith failtest

                let mount =
                    {
                        prefix = "fixture"
                        required = true
                        readOnly = false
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
                                workspace = Galatea.Agent.Workspace.Dir(root, WorkspaceAccess.ReadWrite)
                                extraDirs = []
                                profile = None
                                rawPrompt = false
                                tools = Set.empty
                                mode = PermissionMode.Bypass
                                escalation = EscalationPolicy.Auto
                            }
                        directory = Some root
                        sessionDirectory = root
                        worktreeReads = fun _ -> Task.FromResult(Ok(None, []))
                        reviewedPath = None
                        reviewedRevision = None
                        offeredTools = fun () -> []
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
                    do!
                        Fixtures.eventually 15. "retiring MCP call starts" (fun () ->
                            File.Exists(pidFile + ".calling"))

                    let! result = tools.reload host [] CancellationToken.None

                    Expect.isOk result "the mount is retired"
                    Expect.isTrue (alive pid && alive childPid) "retirement waits before shutdown"
                    do! (tools.close ()).WaitAsync(TimeSpan.FromSeconds 9.)
                    Expect.isFalse blocked.Task.IsCompleted "the original drain remains blocked"

                    do!
                        Fixtures.eventually 15. "shutdown force-closes the process group" (fun () ->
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
                withHostDirectory (fun root data ->
                    task {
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

                        use _shutdown = stopHostOnExit host

                        do! waitForHost host
                        use client = new Client(data, root)

                        let settings id operation =
                            task {
                                client.Send(Request.Settings(id, operation))
                                return! client.Until(hasId id)
                            }

                        let items (event: JsonElement) =
                            Expect.equal (TestJson.operation event) "settings" (event.GetRawText())
                            (TestJson.payload event).GetProperty("items")

                        let update id version (mounts: JsonElement list) =
                            task {
                                let section =
                                    TestJson.objectValue [ "kind", box "mcp"; "mcp_mount_dto", box mounts ]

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

                        let initialize selector selected =
                            task {
                                let setup =
                                    { SessionSetup.empty with
                                        workdir = Some(AbsolutePath.create root)
                                        tools = selected
                                    }

                                client.Send(
                                    Request.Message
                                        {
                                            id = selector
                                            text = "setup"
                                            attachments = []
                                            non_interactive = false
                                            context_only = true
                                            json_schema = None
                                            command = None
                                            admission = MessageAdmission.Default
                                            target = MessageTarget.Selector(selector, setup)
                                        }
                                )

                                let! reply = client.Until(hasId selector)

                                Expect.equal (TestJson.operation reply) "session.message" (reply.GetRawText())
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
                                            snapshot.GetProperty("binding").GetProperty("tools").EnumerateArray()
                                            |> Seq.map (fun value -> value.GetString() |> nonNull)
                                            |> Set.ofSeq

                                        text "selector" snapshot, names)
                                    |> Map.ofList
                            }

                        let skillDescription id =
                            task {
                                let query =
                                    CapabilityQuery.create
                                        {
                                            session_id = Some(SessionTarget.ofSelector "default")
                                            profile = None
                                            query = "skill"
                                            page_size = 30
                                            cursor = None
                                        }
                                    |> Result.defaultWith failtest

                                client.Send(Request.Settings(id, SettingsRequest.Capabilities query))

                                let! result = client.Until(hasId id)

                                Expect.equal (TestJson.operation result) "settings.capabilities" (result.GetRawText())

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
                        let! initial = settings "initial" (SettingsRequest.Get None)
                        let version event = text "version" event

                        let! added = update "add-mcp" (version (items initial)) [ original ]

                        Expect.isFalse (added.GetProperty("restart_required").GetBoolean()) "mount applied on save"

                        let mounted = File.ReadAllText oldPid |> Int32.Parse
                        let! unchanged = settings "unchanged" SettingsRequest.Reload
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
                            Fixtures.eventually 15. "provisional MCP mount closes after rollback" (fun () ->
                                not (alive provisional))

                        let! previous = selectedTools "after-failure"

                        Expect.isTrue (previous["default"].Contains oldTool) "failed reload preserves prior tools"

                        let! restored = update "restore-mcp" (version rejected) [ original ]

                        Expect.isFalse
                            (restored.GetProperty("restart_required").GetBoolean())
                            "successful reload clears the flag"

                        use printing =
                            start data root [ "-p"; "--permission-mode"; "bypass"; "hold-response" ]

                        printing.StandardInput.Close()
                        let output = printing.StandardOutput.ReadToEndAsync()
                        let errors = printing.StandardError.ReadToEndAsync()

                        use _cleanup =
                            onExit (fun () ->
                                File.WriteAllText(release, "")
                                stopHost printing)

                        do! provider.Entered.WaitAsync(TimeSpan.FromSeconds 10.)
                        let skills = Path.Combine(data, "skills")

                        Directory.CreateSymbolicLink(skills, Path.Combine(root, "missing")) |> ignore

                        let! invalid = settings "invalid-skills" SettingsRequest.Reload

                        Expect.equal (TestJson.operation invalid) "error" "a linked Skills directory refuses reload"

                        Expect.isTrue (alive mounted) "invalid Skills kept the old catalog"

                        File.Delete skills

                        let skill = Directory.CreateDirectory(Path.Combine(skills, "example")).FullName

                        File.WriteAllText(
                            Path.Combine(skill, "SKILL.md"),
                            "---\nname: example\ndescription: Example skill\n---\nLocal instructions"
                        )

                        let! skillResult = settings "add-skill" SettingsRequest.Reload
                        items skillResult |> ignore
                        let! description = skillDescription "catalog-added"

                        Expect.stringContains description "example: Example skill" "reload publishes the new Skill"

                        let! selected = selectedTools "skill-selection"

                        Expect.isTrue (selected["default"].Contains "skill") "the default root keeps the Skill tool"

                        Expect.equal selected["limited"] (set [ "read" ]) "restricted root persists"

                        Expect.isEmpty selected["chat"] "chat-only root persists"

                        let path = Config.configurationPath data

                        let saved = Json.Nodes.JsonNode.Parse(File.ReadAllText(path)) |> nonNull

                        saved["mcp"] <- TestJson.node [ replacement ]

                        File.WriteAllText(path, saved.ToJsonString())
                        let! replaced = settings "replace-mcp" SettingsRequest.Reload
                        let replaced = items replaced

                        Expect.isFalse
                            (replaced.GetProperty("restart_required").GetBoolean())
                            "the replacement is active"

                        Expect.isTrue (alive mounted) "the streaming model step retains its old adapter"

                        let replacedPid = File.ReadAllText replacementPid |> Int32.Parse

                        Expect.notEqual replacedPid mounted "only the modified server reconnects"

                        let! selected = selectedTools "replacement-selection"

                        Expect.isTrue (selected["default"].Contains newTool) "default root receives the replacement"

                        Expect.isFalse (selected["default"].Contains oldTool) "old name is removed"

                        provider.Release()

                        do!
                            Fixtures.eventually 15. "retired MCP tool starts" (fun () ->
                                File.Exists(oldPid + ".calling"))

                        Expect.isTrue (alive mounted) "retired mount drains its active call"

                        let! removed = update "remove-mcp" (version replaced) []

                        Expect.isFalse (removed.GetProperty("restart_required").GetBoolean()) "removal is applied live"

                        do! Fixtures.eventually 15. "replacement MCP exits" (fun () -> not (alive replacedPid))

                        Expect.isTrue (alive mounted) "another reload does not truncate the older call"

                        File.WriteAllText(release, "")
                        do! Galatea.TestSupport.TestWait.Exit printing
                        let! errors = errors
                        let! output = output
                        Expect.equal printing.ExitCode 0 errors

                        Expect.stringContains output "Mock reply:" "the model completes after the retired call settles"

                        do! Fixtures.eventually 15. "old MCP drains and exits" (fun () -> not (alive mounted))

                        use store = agentStore data

                        let active =
                            store.OpenRootSessions()
                            |> List.find (fun session -> session.settings.mode = PermissionMode.Bypass)

                        let history =
                            store.Path active.id
                            |> List.map (fun message -> Transcript.formatBody message.body)
                            |> String.concat "\n"

                        Expect.stringContains
                            history
                            "old mount completed"
                            "the retired MCP call completed without transport interruption"

                        File.Delete(Path.Combine(skill, "SKILL.md"))
                        let! rescanned = settings "remove-skill" SettingsRequest.Reload
                        items rescanned |> ignore
                        let! description = skillDescription "catalog-removed"

                        Expect.isFalse
                            (description.Contains("example: Example skill"))
                            "reload removes retired Skill metadata"

                        Expect.stringContains description "galatea-guide:" "the guide stays discoverable"

                        let! selected = selectedTools "skill-removed"

                        Expect.isTrue
                            (selected["default"].Contains "skill")
                            "the built-in guide remains available after removing the last user Skill"
                    })
            suspendedRetirementTest
            forcedRetirementTest
        ]

let private guideTest =
    testCaseTask "model loads the offline guide with the active host and Session configuration" (fun () ->
        withHostDirectory (fun root data ->
            task {

                let offers = ConcurrentQueue<string list>()

                use provider =
                    new MockProviderServer(
                        observeRequest =
                            (fun request ->
                                request.GetProperty("tools").EnumerateArray()
                                |> Seq.map (fun tool -> text "name" tool |> nonNull)
                                |> Seq.sort
                                |> Seq.toList
                                |> offers.Enqueue),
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

                use _shutdown = stopHostOnExit host

                do! waitForHost host

                let! code, _, errors =
                    command data root [ "-p"; "--permission-mode"; "bypass"; "Describe this Session" ]

                Expect.equal code 0 errors
                use store = agentStore data
                let session = store.OpenRootSessions() |> List.exactlyOne

                let guide =
                    store.Path session.id
                    |> List.pick (fun message ->
                        match message.body with
                        | MessageBody.Result("guide-call", TaskReply.Finished(Outcome.Returned [ Part.Text guide ])) ->
                            Some guide
                        | _ -> None)

                let offered = Seq.head offers
                Expect.contains session.settings.tools "ask_user" "selected for the Session"
                Expect.isFalse (List.contains "ask_user" offered) "omitted on the print turn"

                for expected in
                    [
                        "# Galatea guide"
                        "Working directory: " + root
                        "Model: mock-model"
                        "Provider profile: mock"
                        "Permission mode: Bypass"
                        "Escalation policy: " + string session.settings.escalation
                        "Selected tools: " + String.concat ", " session.settings.tools
                        "Offered tools: " + String.concat ", " offered + "\n"
                        "Mounted MCP servers: sample"
                        "Installed user Skills: review"
                        "Available Profiles: reader"
                    ] do
                    Expect.stringContains guide expected "the guide uses the current binding and mounted catalog"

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
            }))

let tests =
    testList
        "host processes"
        [
            helperProcessTests
            cliTests
            testList "print admission/unit" [ printAdmissionTests; forkAdmissionTests ]
            printOutputTests
            printCancelGatingTests
            printProcessTests
            testList "named Sessions/e2e" [ namedSessionProcessTests; rejectedForkProcessTest ]
            reloadProcessTests
            testList
                "integration"
                [
                    guideTest
                    testCaseTask "host rejects unsupported options with host usage"
                    <| fun () ->
                        withHostDirectory (fun root data ->
                            task {
                                let! code, body, errors = command data root [ "host"; "--unknown" ]
                                Expect.equal code 2 errors
                                Expect.isEmpty body "no standard output"

                                Expect.equal
                                    errors
                                    "galatea: Usage: galatea host [--background]\n"
                                    "unsupported option"
                            })
                    testCaseTask "worktree CLI lists every page and exits two after a Git removal failure"
                    <| fun () ->
                        withHostDirectory (fun root data ->
                            task {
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
                                Fixtures.withDirectory "galatea-host-" (fun root ->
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

                                                Expect.stringContains output "--add-dir <dir>" "read-write grant"
                                                Expect.stringContains output "--add-dir-ro <dir>" "read-only grant"

                                                Expect.stringContains
                                                    output
                                                    "the flags replace all extra directories"
                                                    "headless continuation replacement is explicit"

                                            Expect.isFalse
                                                (Directory.Exists data)
                                                "help creates no configuration or store"

                                        return ()
                                    })

                        }

                    testCaseTask "subcommand help and invalid flags do not start a host or touch the store"
                    <| fun () ->
                        Fixtures.withDirectory "galatea-host-" (fun root ->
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

                    testCaseTask "migrate reports a Session whose extra directory moves"
                    <| fun () ->
                        withHostDirectory (fun root data ->
                            task {
                                let primary = Directory.CreateDirectory(Path.Combine(root, "primary")).FullName
                                let oldPath = Directory.CreateDirectory(Path.Combine(root, "old")).FullName
                                let newPath = Directory.CreateDirectory(Path.Combine(root, "new")).FullName

                                do
                                    use store = agentStore data

                                    let settings: Settings =
                                        {
                                            providerProfile = None
                                            instructions = None
                                            model = "fixture"
                                            effort = None
                                            workspace = Workspace.Dir(primary, WorkspaceAccess.ReadWrite)
                                            extraDirs =
                                                [
                                                    {
                                                        path = oldPath
                                                        access = WorkspaceAccess.ReadOnly
                                                    }
                                                ]
                                            profile = None
                                            rawPrompt = false
                                            tools = Set.empty
                                            mode = PermissionMode.Default
                                            escalation = EscalationPolicy.Ask
                                        }

                                    store.CreateSession(
                                        settings,
                                        SessionLineage.Root(Some "relocated"),
                                        None,
                                        DateTimeOffset.UtcNow
                                    )
                                    |> Result.defaultWith failtest
                                    |> ignore

                                for flags, expectedPath in [ [ "--dry-run" ], oldPath; [], newPath ] do
                                    let! code, output, errors =
                                        command data root ([ "migrate"; oldPath; newPath ] @ flags)

                                    Expect.equal code 0 errors
                                    Expect.stringContains output "relocated" "identifies the Session"

                                    Expect.stringContains
                                        output
                                        $"extra directory: {oldPath} -> {newPath}"
                                        "reports the moved mount"

                                    use store = agentStore data
                                    let session = store.OpenRootSessions() |> List.exactlyOne

                                    Expect.equal
                                        session.settings.workspace
                                        (Workspace.Dir(primary, WorkspaceAccess.ReadWrite))
                                        "primary workspace is preserved"

                                    Expect.equal
                                        session.settings.extraDirs
                                        [
                                            {
                                                path = expectedPath
                                                access = WorkspaceAccess.ReadOnly
                                            }
                                        ]
                                        "only live migration updates the directory"
                            })

                    testCaseTask "CLI guidance identifies configuration failures before starting a host"
                    <| fun () ->
                        task {
                            do!
                                Fixtures.withDirectory "galatea-host-" (fun root ->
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
                        Fixtures.withDirectory "galatea-host-" (fun root ->
                            task {
                                let data = Path.Combine(root, "not-created")
                                let extra = Directory.CreateDirectory(Path.Combine(root, "extra")).FullName

                                for arguments in
                                    [
                                        []
                                        [ "setup" ]
                                        [ "attach" ]
                                        [ "attach"; "saved" ]
                                        [ "-c" ]
                                        [ "-r"; "saved" ]
                                        [ "--add-dir"; extra ]
                                        [ "-w"; "--add-dir-ro"; "." ]
                                    ] do
                                    let! code, output, errors = commandWithInput data root arguments "prompt"
                                    Expect.equal code 2 "a terminal is required"
                                    Expect.isEmpty output "the diagnostic is on stderr"

                                    Expect.stringContains
                                        errors
                                        "Use galatea -p for non-interactive runs."
                                        "print guidance"

                                    Expect.isFalse (Directory.Exists data) "a refused launch does not initialize data"

                                let! code, output, errors = commandWithInput data root [ "--add-dir"; "." ] "prompt"

                                Expect.equal
                                    code
                                    2
                                    "an invalid extra directory is refused before checking for a terminal"

                                Expect.isEmpty output "the diagnostic is on stderr"
                                Expect.stringContains errors "duplicates the working directory" "directory diagnostic"

                                Expect.isFalse (Directory.Exists data) "argument parsing does not initialize data"
                            })

                    testCaseTask "a foreground host is refused before store creation when the supervisor lock is held"
                    <| fun () ->
                        Fixtures.withDirectory "galatea-host-" (fun root ->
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
                        Fixtures.withDirectory "galatea-host-" (fun root ->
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
                                    Fixtures.withDirectory "galatea-host-" (fun root ->
                                        task {
                                            use child = start root root [ "host"; "--background" ]
                                            child.StandardInput.Close()

                                            use _shutdown = stopHostOnExit child

                                            do!
                                                Fixtures.eventually 15. "background host ready" (fun () ->
                                                    File.Exists(Fixtures.sharedSocketPath root))

                                            use! _connection =
                                                Fixtures.connectSocket
                                                    (Fixtures.sharedSocketPath root)
                                                    CancellationToken.None

                                            let descriptor fd =
                                                FileInfo($"/proc/%d{child.Id}/fd/%d{fd}").LinkTarget

                                            let log = BackendDiscovery.supervisorLog root

                                            Expect.equal (descriptor 0) "/dev/null" "native stdin reaches EOF"

                                            Expect.equal (descriptor 1) log "native stdout survives the launcher"

                                            Expect.equal (descriptor 2) log "native stderr survives the launcher"
                                        })
                        }

                    testCaseTask "CLI guidance preserves explicit registration selection and does not expose tokens"
                    <| fun () ->
                        task {
                            do!
                                Fixtures.withDirectory "galatea-host-" (fun root ->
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

                                        let registration: ChatGptOAuth.ChatGptRegistration =
                                            {
                                                clientId = "oaiapp_fixture"
                                                subject = "fixture-subject"
                                                email = None
                                                tokens = Some tokens
                                            }

                                        ChatGptCredentials.write defaultPath registration
                                        |> Result.defaultWith (_.message >> failtest)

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
                                            |> Result.defaultWith (_.message >> failtest)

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
                        Fixtures.withDirectory "galatea-host-" (fun root ->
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

                                let registration: ChatGptOAuth.ChatGptRegistration =
                                    {
                                        clientId = "oaiapp_fixture"
                                        subject = "fixture-subject"
                                        email = None
                                        tokens = Some tokens
                                    }

                                ChatGptCredentials.write path registration
                                |> Result.defaultWith (_.message >> failtest)

                                let before = File.ReadAllBytes path

                                do!
                                    task {
                                        let! acquired = ChatGptCredentials.tryAcquire path CancellationToken.None
                                        use _held = acquired |> Result.defaultWith (_.message >> failtest)

                                        ChatGptCredentials.writeText marker "Refresh in progress."
                                        |> Result.defaultWith (_.message >> failtest)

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
                                    (ChatGptAuth.createTrackedSource (ChatGptAuth.AuthorizationLifetime()) path
                                     |> Result.defaultWith (_.message >> failtest))
                                        .Value

                                match! source.authorize CancellationToken.None with
                                | Error error ->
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
                                |> Result.defaultWith (_.message >> failtest)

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
                                Fixtures.withDirectory "galatea-host-" (fun root ->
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
                                    withHostDirectory (fun root data ->
                                        task {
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

                                            use _cleanup =
                                                onExit (fun () ->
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
                                                    })

                                            for owner in
                                                (owners |> List.collect (fun path -> [ path; path + ".child" ])) do
                                                do!
                                                    Fixtures.eventually 15. "MCP process startup" (fun () ->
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

                                                Expect.isGreaterThan pid 1 "fixture process identity is positive"

                                                Expect.notEqual pid host.Id "the fixture cannot name its host"

                                                Expect.notEqual
                                                    pid
                                                    Environment.ProcessId
                                                    "the fixture cannot name the test runner"

                                                if alive pid then
                                                    try
                                                        use child = Process.GetProcessById pid

                                                        identities.Add(pid, child.StartTime.ToUniversalTime().Ticks)
                                                    with :? ArgumentException ->
                                                        ()

                                            if mode = "wait" then
                                                do! stopHost host
                                            else
                                                let! awaited13 = Galatea.TestSupport.TestWait.ForExit(host, 10000)

                                                Expect.isTrue (awaited13) "failed startup exits"

                                            let! error = errors

                                            Expect.equal host.ExitCode (if mode = "wait" then 0 else 2) error

                                            if mode = "bad" then
                                                Expect.stringContains
                                                    error
                                                    "protocol version"
                                                    "the setup failure survives cleanup"

                                            for owner in
                                                (owners |> List.collect (fun path -> [ path; path + ".child" ])) do
                                                let pid = Int32.Parse(File.ReadAllText(owner).Trim())

                                                do!
                                                    Fixtures.eventually
                                                        15.
                                                        "every started mount process exits"
                                                        (fun () -> not (alive pid))

                                            Expect.isFalse
                                                (Fixtures.hasSharedHost data)
                                                "failed or cancelled setup never publishes a host"

                                            let! _ = output
                                            return ()
                                        })

                        }
                    testCaseTask "optional MCP setup failure leaves local Sessions available"
                    <| fun () ->
                        task {
                            if not (OperatingSystem.IsLinux()) then
                                skiptest "Linux process regression"

                            do!
                                withHostDirectory (fun root data ->
                                    task {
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

                                        use _shutdown = stopHostOnExit host

                                        do!
                                            Fixtures.eventually
                                                15.
                                                "optional failure does not prevent startup"
                                                (fun () -> Fixtures.hasSharedHost data || host.HasExited)


                                        let! awaited30 =
                                            task {
                                                if host.HasExited then
                                                    return! errors
                                                else
                                                    return "host remains available"
                                            }

                                        Expect.isFalse host.HasExited (awaited30)
                                        use client = new Client(data, root)

                                        client.Send(Request.Subscribe("sub-main", Some "main"))

                                        let! ack = client.Until(hasId "sub-main")

                                        Expect.equal (TestJson.operation ack) "session.subscribe" (ack.GetRawText())

                                        let! receipt = client.Message "local-after-optional-failure" "main" "hello"

                                        let session = text "session" receipt

                                        let! awaited32 =
                                            client.Until(fun event ->
                                                TestJson.assistantReply event
                                                |> Option.exists (fun (owner, reply) ->
                                                    Some owner = Option.ofObj session && reply = "Mock reply: hello"))

                                        awaited32 |> ignore

                                        Expect.equal provider.RequestCount 1 "the local provider answered once"

                                        client.Close()

                                        Expect.isFalse host.HasExited "shared host survives client exit"

                                        do! stopHost host
                                        let! awaited34 = errors
                                        Expect.equal host.ExitCode 0 (awaited34)
                                        let! _ = output
                                        return ()
                                    })

                        }
                    testCaseTask "an orderly host shutdown stops the MCP server and its child"
                    <| fun () ->
                        if not (OperatingSystem.IsLinux()) then
                            skiptest "Linux process observation"

                        withHostDirectory (fun root data ->
                            task {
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

                                use _shutdown = stopHostOnExit host

                                do!
                                    Fixtures.eventually 15. "shared host starts" (fun () ->
                                        Fixtures.hasSharedHost data || host.HasExited)

                                if host.HasExited then
                                    let! diagnostics = errors
                                    failtestf "The host exited before it became ready: %s" diagnostics

                                let pids = [ serverPid; childPid ] |> List.map (File.ReadAllText >> Int32.Parse)

                                Expect.isTrue (List.forall alive pids) "the MCP processes are running"
                                do! stopHost host
                                let! diagnostics = errors
                                Expect.equal host.ExitCode 0 diagnostics

                                do!
                                    Fixtures.eventually 15. "MCP processes terminate" (fun () ->
                                        pids |> List.forall (alive >> not))

                                let! _ = output
                                return ()
                            })
                    testCaseTask "a disabled host shell call cannot start hooks or write its sentinel"
                    <| fun () ->
                        Fixtures.withDirectory "galatea-host-" (fun root ->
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

                                use _shutdown = stopHostOnExit host

                                do! waitForHost host
                                use client = new Client(data, work)
                                let! receipt = client.Message "launch" "main" "exercise shell policy"

                                do!
                                    Fixtures.eventually 15. "the provider receives the denied tool result" (fun () ->
                                        provider.RequestCount >= 2)

                                use store = agentStore data

                                let state =
                                    store.Tasks(SessionId(nonNull (text "session" receipt))) |> List.exactlyOne

                                match state.state with
                                | TaskState.Done(Outcome.Denied _) -> ()
                                | other -> failtestf "expected refusal before launch, got %O" other

                                for name in [ "pre-ran"; "command-ran"; "post-ran" ] do
                                    Expect.isFalse (File.Exists(Path.Combine(work, name))) name
                            })
                    testCaseTask "sandboxed commands survive socket detach and stop on host signal or death"
                    <| fun () ->
                        task {
                            if not (OperatingSystem.IsLinux()) then
                                skiptest "Linux PID namespace lifecycle"

                            for ending in [ "signal"; "killed" ] do
                                do!
                                    withHostDirectory (fun root data ->
                                        task {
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

                                            use _shutdown = stopHostOnExit host

                                            do!
                                                Fixtures.eventually 15. "host listens" (fun () ->
                                                    Fixtures.hasSharedHost data || host.HasExited)

                                            use client = new Client(data, work)
                                            let! receipt = client.Message "launch" "main" "run-shell"

                                            try
                                                do!
                                                    Fixtures.eventually 15. "shell starts" (fun () ->
                                                        File.Exists marker)
                                            with :? AssertException as failure ->
                                                use store = agentStore data

                                                let session = SessionId(nonNull (text "session" receipt))

                                                let tasks = store.Tasks session |> List.map _.state
                                                let transcript = store.Path session |> List.map _.body

                                                failtestf
                                                    "%s (%s, %d provider requests). Tasks: %O. Transcript: %O"
                                                    failure.Message
                                                    ending
                                                    provider.RequestCount
                                                    tasks
                                                    transcript

                                            Expect.isTrue (File.Exists marker) "the command starts in the sandbox"

                                            Expect.isFalse
                                                (Fixtures.lockReleased held)
                                                "the command holds the file lock"

                                            do!
                                                Fixtures.eventually 15. "model observed shell handle" (fun () ->
                                                    provider.RequestCount >= 2)

                                            client.Close()

                                            Expect.isFalse
                                                (Fixtures.lockReleased held)
                                                "client detach leaves work running"

                                            if ending = "signal" then
                                                kill (host.Id, 15) |> ignore
                                            else
                                                host.Kill()

                                            let! exited = Galatea.TestSupport.TestWait.ForExit(host, 10000)

                                            Expect.isTrue exited "host exits within its cleanup wait"

                                            if ending <> "killed" then
                                                let! diagnostics = errors
                                                Expect.equal host.ExitCode 0 diagnostics

                                            do!
                                                Fixtures.eventually
                                                    15.
                                                    "sandboxed command releases its lock"
                                                    (fun () -> Fixtures.lockReleased held)

                                            let! _ = output
                                            return ()
                                        })
                        }
                    testCaseTask "clients share an explicit host which survives its last client"
                    <| fun () ->
                        task {
                            if not (OperatingSystem.IsLinux()) then
                                skiptest "Linux process regression"

                            return!
                                withHostDirectory
                                <| fun root data ->
                                    task {
                                        use provider = new MockProviderServer()
                                        provider.Configure data
                                        use host = start data root [ "host" ]
                                        let errors = host.StandardError.ReadToEndAsync()
                                        let output = host.StandardOutput.ReadToEndAsync()
                                        let path = data

                                        do!
                                            task {
                                                use _cleanup =
                                                    onExit (fun () ->
                                                        provider.Release()
                                                        stopHost host)

                                                do!
                                                    Fixtures.eventually 15. "explicit host listens" (fun () ->
                                                        Fixtures.hasSharedHost path)

                                                use first = new Client(data, root)
                                                use second = new Client(data, root)
                                                let! receipt = first.Message "a" "shared" "hold-response"
                                                let session = text "session" receipt |> nonNull

                                                do! provider.Entered.WaitAsync(TimeSpan.FromSeconds 10.)

                                                second.Send(
                                                    Request.Rename("rename", { session_id = session; title = "共同会话" })
                                                )

                                                let! renamed = second.Until(hasId "rename")

                                                Expect.equal
                                                    (TestJson.operation renamed)
                                                    "session.rename"
                                                    "second client can change the same Session"

                                                let! observed =
                                                    first.Until(fun item ->
                                                        TestJson.operation item = "session.detail"
                                                        && (match (TestJson.payload item).TryGetProperty "title" with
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

                                                Expect.isFalse host.HasExited "closing clients does not stop owned work"

                                                provider.Release()
                                                use later = new Client(data, root)

                                                do!
                                                    Fixtures.eventually 15. "accepted work finishes" (fun () ->
                                                        use store = agentStore data
                                                        store.Sessions() |> List.exists (answered store))

                                                let! awaited48 = later.Sessions "saved"

                                                let saved =
                                                    awaited48 |> List.find (fun item -> text "session" item = session)

                                                Expect.equal (text "title" saved) "共同会话" "same Session persists"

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
                                            }

                                        let! awaited50 = errors
                                        Expect.equal host.ExitCode 0 (awaited50)
                                        Expect.isFalse (Fixtures.hasSharedHost path) "shutdown removes discovery"
                                        let! _ = output
                                        return ()
                                    }
                        }
                    testCaseTask "host serves Group requests and preserves the stored Session profile"
                    <| fun () ->
                        withHostDirectory (fun root data ->
                            task {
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
                                            workspace = Galatea.Agent.Workspace.Dir(root, WorkspaceAccess.ReadWrite)
                                            extraDirs = []
                                            profile = Some "editor"
                                            rawPrompt = true
                                            tools = Set.empty
                                            mode = PermissionMode.Default
                                            escalation = EscalationPolicy.Ask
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
                                    task {
                                        use _shutdown = stopHostOnExit host

                                        do!
                                            Fixtures.eventually 15. "group host listens" (fun () ->
                                                Fixtures.hasSharedHost data || host.HasExited)

                                        if host.HasExited then
                                            let! detail = errors
                                            failtestf "Group host exited before listening: %s" detail

                                        use client = new Client(data, root)

                                        let! detail = client.Detail "profile" "existing"

                                        Expect.equal (text "profile" detail) "editor" "profile visible at attach"

                                        client.Send(Request.Group("groups", GroupRequest.List(None, None)))

                                        let! listed = client.Until(hasId "groups")
                                        Expect.equal (TestJson.operation listed) "group" "new group envelope"

                                        Expect.equal
                                            ((TestJson.payload listed)
                                                .GetProperty("items")
                                                .GetProperty("groups")
                                                .GetArrayLength())
                                            0
                                            "old groups are offline"

                                        client.SendRaw """{"kind":"channel","id":"legacy","operation":"list"}"""

                                        let! refused = client.Until(hasId "legacy")

                                        Expect.equal (TestJson.operation refused) "error" "legacy requests are refused"
                                    }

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
                                withHostDirectory
                                <| fun root data ->
                                    task {

                                        use _host = stopBackgroundHostOnExit data root

                                        let! code, output, errors = command data root [ "list" ]
                                        Expect.equal code 0 errors
                                        Expect.equal output "" "a new application directory has no Sessions"

                                        let! code, output, errors = command data root [ "list" ]
                                        Expect.equal code 0 errors
                                        Expect.equal output "" "a second command succeeds during retirement or restart"

                                        do!
                                            Fixtures.eventually 15. "background host stops" (fun () ->
                                                not (File.Exists(Fixtures.sharedSocketPath data)))
                                    }
                        }
                    testCaseTask "CLI list and stop drain snapshots across multiple Session pages"
                    <| fun () ->
                        withHostDirectory (fun root data ->
                            task {
                                let selectors = [ for index in 1..40 -> sprintf "session-%02d" index ]

                                use _host = stopBackgroundHostOnExit data root

                                let! code, _, errors = command data root [ "list" ]
                                Expect.equal code 0 errors

                                let mutable supervisor = None

                                do!
                                    Fixtures.eventually 15. "the background host releases its lock" (fun () ->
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
                                            workspace = Galatea.Agent.Workspace.Dir(root, WorkspaceAccess.ReadWrite)
                                            extraDirs = []
                                            profile = None
                                            rawPrompt = false
                                            tools = Set.empty
                                            mode = PermissionMode.Default
                                            escalation = EscalationPolicy.Ask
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

                                use _shutdown = stopHostOnExit host

                                do! waitForHost host
                                let! code, output, errors = command data root [ "list" ]
                                Expect.equal code 0 errors

                                let listed =
                                    output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                                    |> Array.map (fun line -> line.Split('\t')[0])

                                Expect.equal (Set.ofArray listed) (Set.ofList selectors) "all pages complete"

                                Expect.hasLength listed selectors.Length "each Session appears once"

                                let! code, output, errors = command data root [ "stop"; selectors.Head ]

                                Expect.equal code 0 errors

                                Expect.stringContains output selectors.Head "the targeted stop receives its receipt"

                                let! code, _, errors = command data root [ "stop" ]
                                Expect.equal code 0 errors

                                do!
                                    Fixtures.eventually 15. "background host stops" (fun () ->
                                        not (Fixtures.hasSharedHost data))
                            })

                    testCaseTask "concurrent launches survive background host lock contention"
                    <| fun () ->
                        task {
                            return!
                                withHostDirectory
                                <| fun root data ->
                                    task {

                                        use _host = stopBackgroundHostOnExit data root

                                        let! results =
                                            System.Threading.Tasks.Task.WhenAll(
                                                [| command data root [ "list" ]; command data root [ "list" ] |]
                                            )

                                        for code, _, errors in results do
                                            Expect.equal code 0 ("both launches attach: " + errors)

                                        do!
                                            Fixtures.eventually 15. "shared host retires after both commands" (fun () ->
                                                not (File.Exists(Fixtures.sharedSocketPath data)))
                                    }
                        }
                    testCaseTask "stop refuses an absent host"
                    <| fun () ->
                        withHostDirectory (fun root data ->
                            task {
                                use child = start data root [ "stop" ]
                                let errors = child.StandardError.ReadToEndAsync()
                                child.StandardInput.Close()
                                use _cleanup = killProcessOnExit child

                                let! exited = Galatea.TestSupport.TestWait.ForExit(child, 10000)
                                Expect.isTrue exited "refusal exits promptly"
                                Expect.equal child.ExitCode 2 "unsupported launch fails"
                                let! errors = errors
                                Expect.isNotEmpty errors "failure explains the launch requirement"
                                Expect.isFalse (Directory.Exists data) "refusal does not create an owner or store"
                            })

                    testCaseTask "status refuses an absent host and rejects unsupported arguments"
                    <| fun () ->
                        withHostDirectory (fun root data ->
                            task {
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
                        withHostDirectory (fun root data ->
                            task {
                                Galatea.App.Common.AgentDirectory.initialize data

                                let child =
                                    use store = agentStore data

                                    let settings =
                                        {
                                            providerProfile = None
                                            instructions = None
                                            model = "stored-model"
                                            effort = None
                                            workspace = Galatea.Agent.Workspace.Dir(root, WorkspaceAccess.ReadWrite)
                                            extraDirs = []
                                            profile = None
                                            rawPrompt = false
                                            tools = Set.empty
                                            mode = PermissionMode.Default
                                            escalation = EscalationPolicy.Ask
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
                                                     Some(SessionId(SessionTarget.ofSelector selector))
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
                                    task {
                                        use _shutdown = stopHostOnExit host

                                        do!
                                            Fixtures.eventually 15. "host listens" (fun () ->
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

                                        let sessions = snapshot.GetProperty("sessions").EnumerateArray() |> Seq.toList

                                        Expect.hasLength
                                            sessions
                                            1600
                                            "status merges every page including the parent and child"

                                        Expect.equal
                                            (sessions |> List.map (text "session") |> Set.ofList |> Set.count)
                                            1600
                                            "unique IDs"

                                        Expect.isTrue
                                            (sessions |> List.forall (fun row -> text "title" row = String('<', 512)))
                                            "512-byte titles"

                                        use raw = new Client(data, root)
                                        do! checkStatusPage raw None 0

                                        let parent =
                                            sessions |> List.find (fun session -> text "selector" session = "active")

                                        let child =
                                            sessions |> List.find (fun session -> text "session" session = child)

                                        Expect.equal
                                            (text "parent" child)
                                            (text "session" parent)
                                            "the JSON identifies the parent"

                                        let parentIndex =
                                            sessions
                                            |> List.findIndex (fun row -> text "session" row = text "session" parent)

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
                                            task {
                                                use _shutdown = stopHostOnExit watch

                                                use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

                                                let! first = watch.StandardOutput.ReadLineAsync(deadline.Token)

                                                let! next = watch.StandardOutput.ReadLineAsync(deadline.Token)

                                                let first, next = parse (nonNull first), parse (nonNull next)

                                                Expect.equal
                                                    (text "instance" first)
                                                    (text "instance" next)
                                                    "same host during watch"

                                                Expect.isGreaterThan
                                                    (next.GetProperty("uptime_ms").GetInt64())
                                                    (first.GetProperty("uptime_ms").GetInt64())
                                                    "watch refreshes the facts"

                                                Expect.equal (kill (watch.Id, 15)) 0 "send SIGTERM to watch"

                                                do! watch.WaitForExitAsync(deadline.Token)
                                                let! error = watchErrors
                                                Expect.equal watch.ExitCode 0 error
                                            }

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

                                        let! code, output, error = command data root [ "delete"; "--force"; "active" ]

                                        Expect.equal code 0 error

                                        Expect.stringContains
                                            output
                                            "Deleted active (2 Session(s) removed)."
                                            "forced subtree deletion confirmed"

                                        let! code, output, error = command data root [ "delete"; "extra"; "--force" ]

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
                                    }

                                let! error = errors
                                Expect.equal host.ExitCode 0 error
                                let! _ = hostOutput
                                return ()
                            })
                ]
        ]
