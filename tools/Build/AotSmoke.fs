module internal AotSmoke

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.IO.Compression
open System.Net.Sockets
open AotProcess
open AotTerminal
open AotProvider.Json

let private path a b = Path.Combine(a, b)
let private writeJson file write = File.WriteAllText(file, render write)
let private readJson file = File.ReadAllText file |> parse

let private verifyMcpRequests marker =
    // Parse the exact stdio frames independently of the shell fixture's field extraction.
    let mutable calls = 0

    for line in File.ReadLines(marker + ".requests") do
        let request = parse line

        if fst (request.TryGetProperty "id") then
            match text "method" request with
            | "initialize" -> text "protocolVersion" (field "params" request) |> ignore
            | "tools/list" -> ()
            | "tools/call" ->
                require (text "name" (field "params" request) = "echo") $"Unknown MCP tool: {request}"
                calls <- calls + 1
            | method -> invalidOp $"Unexpected MCP request: {method}"

    require (calls = 3) $"Expected three stdio MCP tool calls, got {calls}"

let private configure token repo root data url terminal cli =
    task {
        let cfg = path data "config.json"

        let providers kinds =
            obj
                [
                    for kind in kinds do
                        kind, obj [ "kind", str kind; "key_env", str "AOT_KEY"; "base_url", str url ]
                ]

        writeJson cfg (obj [ "providers", providers [ "openai" ] ])

        do!
            task {
                use term: Terminal = terminal [ "setup" ]
                do! term.Expect(@"Text\s*only", 12.)
                term.Send "\t\r"
                do! term.Expect(@"Choose\s*a\s*provider", 30.)
                term.Send "\r"
                do! term.Expect(@"environment\s*key\s*is\s*ready", 12.)
                term.Send "\r"
                do! term.Expect(@"Save\s*&\s*launch", 12.)
                // The PTY transcript may contain only the changed suffix when the previous row
                // already showed "gpt-". Verify the full saved model in config.json below.
                do! term.Expect(@"\b4o\b", 12.)
                term.Send "\u0013"
                do! term.Expect(@"Model\s*saved", 12.)
                let! status = cli [ "status"; "--json" ]
                let host = (status |> parse |> field "pid").GetInt32()
                term.Send "\u0003"
                do! term.Finish()

                // Setup attaches through the background host, which exits once its last client leaves.
                do!
                    until token 12. "Setup host did not exit" (fun () ->
                        match waitPid host 1 with
                        | Some(0, _) -> None
                        | Some(_, 0) -> Some()
                        | Some(_, status) -> failwithf "Setup host wait status %d" status
                        | None -> invalidOp "Lost setup host wait status")
            }

        let config = readJson cfg
        let model = field "model" config

        require
            (model.EnumerateObject() |> Seq.length = 2
             && text "provider" model = "openai"
             && text "model" model = "gpt-4o")
            $"Unexpected setup model: {model}"

        printfn "PTY setup saved openai / gpt-4o"
        let helper = path root "fixture.sh"
        File.Copy(path repo "tests/Aot/fixture.sh", helper)
        let quote (s: string) = "'" + s.Replace("'", "'\\''") + "'"

        let mcp =
            obj
                [
                    "prefix", str "local"
                    "command", str "/bin/sh"
                    "args", arr [ str helper; str "mcp"; str (path root "mcp.pid") ]
                ]

        let hook =
            obj
                [
                    "matcher", str "mcp__local__echo"
                    "command",
                    str (String.concat " " [ "exec /bin/sh"; quote helper; "hook"; quote (path root "hooks") ])
                ]

        writeJson
            cfg
            (obj
                [
                    for p in config.EnumerateObject() do
                        if not (List.contains p.Name [ "providers"; "mcp"; "hooks" ]) then
                            p.Name, p.Value.WriteTo
                    "providers", providers (List.map fst AotProvider.routes)
                    "mcp", arr [ mcp ]
                    "hooks", obj [ "post_tool_use", arr [ hook ] ]
                ])
    }

let private checkHook token marker (groups: HashSet<int>) () =
    let hooks = File.ReadAllLines marker
    require (hooks.Length = groups.Count + 1) $"Unexpected hook count {hooks.Length}"
    let hook = parse (Array.last hooks)

    let leader, group, child =
        hook[1].GetInt32(), hook[2].GetInt32(), hook[3].GetInt32()

    require
        (hook.GetArrayLength() = 4
         && text "event" hook[0] = "post_tool_use"
         && leader = group
         && groups.Add group)
        $"Unexpected hook: {hook}"

    gone token [ leader; child ]

let private checkExe executable pid =
    let actual = FileInfo($"/proc/{pid}/exe").LinkTarget
    require (actual = executable) $"Process {pid} runs {actual}, expected {executable}"

let private verifyStages token root golden work data executable env selector =
    task {
        let companion = path data "companions/golden"
        let source = path golden "companion"

        for file in Directory.GetFiles(source, "*", SearchOption.AllDirectories) do
            let target = path companion (Path.GetRelativePath(source, file))
            Directory.CreateDirectory(Path.GetDirectoryName(target) |> nonNull) |> ignore
            File.Copy(file, target)

        let prefs = path data "tui.json"
        writeJson prefs (obj [ "companion", obj [ "mode", str "golden"; "display", str "chars" ] ])

        do!
            task {
                use term = new Terminal(executable, [ "attach"; selector ], work, env, token)
                do! term.Expect(@"Context\s*compacted", 12.)
                do! term.Expect(@"(?:🬂){5,}", 12.)
                term.Send "\u0003"
                do! term.Finish()
            }

        printfn "PTY attach rendered the golden companion Chars frame"
        let model = path work "triangle.pmx"
        AotGraphics.writeTriangle model
        writeJson prefs (obj [ "avatar", obj [ "model", str model; "display", str "kitty" ] ])

        let icd =
            Directory.GetFiles("/usr/share/vulkan/icd.d", "lvp_icd*.json")
            |> Array.exactlyOne

        let metrics = path root "frames.json"

        let gpu =
            env
            |> Map.add "VK_DRIVER_FILES" icd
            |> Map.add "VK_ICD_FILENAMES" icd
            |> Map.add "GALATEA_GPU" "llvmpipe"
            |> Map.add "GALATEA_GPU_BACKEND" "vulkan"
            |> Map.add "GALATEA_FRAME_METRICS" metrics

        use term = new Terminal(executable, [ "attach"; selector ], work, gpu, token)
        do! term.Expect("\u001b_Ga=T,f=100", 45.)
        do! AotGraphics.readFrames token term

        let worker =
            children term.Pid
            |> Array.filter (fun pid ->
                File.ReadAllText($"/proc/{pid}/cmdline").Split('\u0000')
                |> Array.contains "--avatar-worker")
            |> Array.exactlyOne

        checkExe executable worker
        do! finishWithWorker token term worker
        let count = (readJson metrics |> field "completedFrames").GetInt32()
        require (count >= 2 && not (Directory.Exists $"/proc/{worker}")) $"Worker {worker} left with {count} frames"
        printfn "Vulkan llvmpipe: %d completed frames, two verified 960x640 RGB PNGs, worker exit 0" count
    }

let run token repo binary root =
    task {
        let golden = path repo "tests/Galatea.App.Tests/Golden"

        let app, work, home, bins =
            path root "app", path root "workspace", path root "home", path root "path"

        let data = path home ".galatea"

        for directory in [ app; work; data; bins ] do
            Directory.CreateDirectory directory |> ignore

        File.SetUnixFileMode(home, UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute)
        let executable = path app "galatea"
        File.Copy(binary, executable)

        let systemTool tool =
            [ "/bin"; "/usr/bin" ]
            |> List.map (fun dir -> path dir tool)
            |> List.find File.Exists

        for tool in [ "sh"; "bash"; "git"; "bwrap"; "setsid"; "env" ] do
            File.CreateSymbolicLink(path bins tool, systemTool tool) |> ignore

        let env =
            Map.ofList
                [
                    "HOME", home
                    "GALATEA_HOME", data
                    "PATH", bins
                    "DOTNET_ROOT", ""
                    "TERM", "xterm-256color"
                    "COLORTERM", "truecolor"
                    "LANG", "C.UTF-8"
                    "AOT_KEY", "local-only"
                    "XDG_RUNTIME_DIR", home
                    "TMPDIR", root
                ]

        require (not (File.Exists(path bins "dotnet"))) "dotnet visible in isolated PATH"
        let cli args = capture token work env executable args

        let measured args =
            task {
                let rss = path root "rss"
                let timer = Stopwatch.StartNew()

                let! result =
                    capture token work env "/usr/bin/time" ([ "-o"; rss; "-f"; "%M"; executable ] @ args)

                printfn
                    "%s: %.2f ms, peak RSS %d KiB"
                    (String.concat " " args)
                    timer.Elapsed.TotalMilliseconds
                    (File.ReadAllText(rss) |> int)

                return result
            }

        let! help = measured [ "--help" ]
        require (help.Contains "Usage: galatea") "Missing help usage"
        let hooks = HashSet<int>()
        let server = new AotProvider.Server(checkHook token (path root "hooks") hooks)
        use _server = server :> IAsyncDisposable

        let terminal args =
            new Terminal(executable, args, work, env, token)

        do! configure token repo root data server.Url terminal cli
        let store = path data "agent/galatea.sqlite"
        Directory.CreateDirectory(path data "agent") |> ignore

        // Replace the empty store the setup host created with the frozen golden store.
        for suffix in [ "-wal"; "-shm" ] do
            File.Delete(store + suffix)

        do
            use file = File.OpenRead(path repo "tests/Galatea.Agent.Tests/Golden/v10.sqlite.gz")
            use gzip = new GZipStream(file, CompressionMode.Decompress)
            use database = File.Create store
            gzip.CopyTo database

        AotProvider.prepareImages golden work
        let socket = path data "host.sock"
        require ((Galatea.UnixFileStatus.entry socket).IsNone) "Host socket existed before attach"

        use keeper =
            new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

        let! host =
            task {
                use client = terminal [ "attach"; "golden" ]
                do! client.Expect(@"Context\s*compacted", 40.)
                keeper.Connect(UnixDomainSocketEndPoint socket)
                let! status = measured [ "status"; "--json" ]
                let pid = (status |> parse |> field "pid").GetInt32()
                checkExe executable pid
                client.Send "\u0003"
                do! client.Finish()
                return pid
            }

        printfn "Supervisor started copied executable as host %d" host
        let! listing = cli [ "list" ]

        require
            (listing.StartsWith("golden\tidle\t", StringComparison.Ordinal)
             && listing.TrimEnd().EndsWith("\t/work", StringComparison.Ordinal))
            $"Unexpected frozen v10 list: {listing}"

        do! AotProvider.verify server cli work
        let marker = readJson (path root "mcp.pid")

        let mcp, group, child =
            marker[0].GetInt32(), marker[1].GetInt32(), marker[2].GetInt32()

        require
            (marker.GetArrayLength() = 3
             && hooks.Count = 3
             && mcp = group
             && not (hooks.Contains group))
            "Expected distinct MCP and hook leaders"

        do! verifyStages token root golden work data executable env (listing.Split('\t')[0])
        let stat = File.ReadAllText($"/proc/{child}/stat")
        let fields = stat.Substring(stat.LastIndexOf(')') + 1).TrimStart().Split(' ')

        require
            (fields[0] <> "Z"
             && fields[0] <> "X"
             && int fields[1] = mcp
             && int fields[2] = group)
            $"MCP no longer owns live sleep: {stat}"

        let! _ = cli [ "stop" ]
        do! gone token [ mcp; child ]
        verifyMcpRequests (path root "mcp.pid")
        keeper.Close()

        do!
            until token 12. "Supervisor host did not exit" (fun () ->
                match waitPid host 1 with
                | Some(0, _) -> None
                | Some(_, 0) -> Some()
                | Some(_, status) -> failwithf "Host wait status %d" status
                | None -> invalidOp "Lost supervisor host wait status")

        noChildren ()

        require
            ((Galatea.UnixFileStatus.entry socket).IsNone
             && Directory.GetFileSystemEntries(app) = [| executable |]
             && not (Path.Exists(path work "avatar")))
            "Unexpected files after shutdown"

        let backup, restored = path root "backup", path root "restored"
        let! _ = cli [ "backup"; backup ]

        let! _ =
            capture token work (Map.add "GALATEA_HOME" restored env) executable [ "restore"; backup ]

        let! result =
            capture
                token
                work
                env
                (systemTool "sqlite3")
                [
                    "-batch"
                    "-bail"
                    "-readonly"
                    "-noheader"
                    path restored "agent/galatea.sqlite"
                    "PRAGMA user_version; PRAGMA journal_mode; SELECT extra_dirs,workspace_path,worktree_id,needs_binding,json_extract(settings,'$.providerProfile') FROM sessions WHERE id='golden'; "
                    + AotProvider.sql
                ]

        require (result = "10\nwal\n[]|||1|\nfts-golden\n") $"Unexpected restored SQLite rows: {result}"
        noChildren ()
        printfn "Clean stop: host exit 0, socket and descendants gone; restored WAL/FTS5 v10 row"
    }
