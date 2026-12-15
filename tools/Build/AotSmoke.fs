module internal AotSmoke

open System
open System.Diagnostics
open System.IO
open System.Net
open System.Net.Sockets
open System.Text
open System.Threading
open System.Threading.Tasks
open ProcessRunner

let private require condition message =
    if not condition then
        invalidOp message

let private listen () =
    let rec bind attempts =
        use probe = new TcpListener(IPAddress.Loopback, 0)
        probe.Start()
        let port = (probe.LocalEndpoint :?> IPEndPoint).Port
        let url = $"http://127.0.0.1:{port}/"
        probe.Stop()
        let server = new HttpListener()

        try
            server.Prefixes.Add url
            server.Start()
            server, url
        with
        | :? HttpListenerException when attempts > 0 ->
            server.Close()
            bind (attempts - 1)
        | _ ->
            // boundary: Release the listener before propagating the bind failure.
            server.Close()
            reraise ()

    bind 15

let private respond (listener: HttpListener) (prompt: string) (ct: CancellationToken) =
    task {
        let! context = listener.GetContextAsync().WaitAsync(ct)
        use response = context.Response
        let request = context.Request

        require
            (request.HttpMethod = "POST"
             && (nonNull request.Url).AbsolutePath.EndsWith("/responses", StringComparison.Ordinal))
            "Expected a Responses request."

        use reader = new StreamReader(request.InputStream)
        let! body = reader.ReadToEndAsync ct
        require (body.Contains(prompt, StringComparison.Ordinal)) $"Missing prompt {prompt}."

        let events =
            "event: response.output_text.delta\ndata: {\"delta\":\"native reply\"}\n\n"
            + "event: response.completed\ndata: {\"response\":{\"usage\":{\"input_tokens\":3,\"output_tokens\":2}}}\n\n"

        let bytes = Encoding.UTF8.GetBytes events
        response.ContentType <- "text/event-stream"
        response.ContentLength64 <- int64 bytes.Length
        do! response.OutputStream.WriteAsync(ReadOnlyMemory bytes, ct)
    }

let run (token: CancellationToken) binary root =
    task {
        let executable = Path.Combine(root, "galatea")
        File.Copy(binary, executable)

        let home =
            Directory.CreateDirectory(Path.Combine(root, "home"), enum<UnixFileMode> 0o700).FullName

        let work = Directory.CreateDirectory(Path.Combine(root, "work")).FullName
        let server, url = listen ()
        use _listener = server

        let config =
            sprintf
                """{"providers":[{"name":"fake","kind":"openai","baseUrl":"%s","apiKey":"fixture"}],
                    "models":[{"name":"main","provider":"fake","model":"mock"}],"defaultModel":"main"}"""
                url

        let path = Path.Combine(home, "config.json")
        File.WriteAllText(path, config)
        File.SetUnixFileMode(path, enum<UnixFileMode> 0o600)

        let env =
            [ "PATH", "/usr/bin:/bin"; "HOME", root; "GALATEA_HOME", home; "LC_ALL", "C" ]

        let cli = capture token work env executable

        let prompt flag text =
            task {
                use deadline = CancellationTokenSource.CreateLinkedTokenSource token
                deadline.CancelAfter(TimeSpan.FromSeconds 30.)

                let cancelOnError (work: Task<'a>) =
                    task {
                        try
                            return! work
                        with ex ->
                            // boundary: Cancel the sibling CLI or HTTP listener immediately on failure.
                            deadline.Cancel()
                            Runtime.ExceptionServices.ExceptionDispatchInfo.Throw ex
                            return Unchecked.defaultof<'a>
                    }

                let output =
                    cancelOnError (capture deadline.Token work env executable [ flag; text ])

                let listener = cancelOnError (respond server text deadline.Token)
                do! Task.WhenAll(listener :> Task, output :> Task)
                let! result = output
                return result.Trim()
            }

        let! doctor = cli [ "doctor" ]
        require (doctor.Contains "provider fake credentials  ok") doctor
        let! answer = prompt "-p" "native-foreground"
        require (answer = "native reply") $"Unexpected foreground answer: {answer}"

        try
            let! id = prompt "--bg" "native-background"
            require (Guid.TryParseExact(id, "N") |> fst) $"Unexpected background session ID: {id}"
            let! status = cli [ "server"; "status" ]
            require (status.Contains "draining=False") status

            let timer = Stopwatch.StartNew()
            let mutable idle = false

            while not idle do
                let! agents = cli [ "agents" ]
                require (agents.Contains id) agents
                idle <- agents.Contains(id + "\tIdle\t")

                if not idle then
                    require (timer.Elapsed < TimeSpan.FromSeconds 10.) $"Background turn never settled: {agents}"
                    do! Task.Delay(50, token)

            let! history = cli [ "logs"; id ]
            require (history.Contains "assistant native reply") history
            let! clean = cli [ "clean" ]
            require (clean.Contains "Removed 0") clean
            let! _ = cli [ "server"; "stop"; "--if-idle" ]

            match! captureResult token work env executable [ "server"; "status" ] with
            | Error(1, stderr, _) when stderr.Trim() = "Server is not running." -> ()
            | Error(code, stderr, stdout) -> invalidOp $"Unexpected status after stop (exit {code}): {stderr} {stdout}"
            | Ok status -> invalidOp $"Server still running after stop: {status}"

            printfn
                "NativeAOT smoke passed for doctor, print, background, status, agents, logs, clean and idle shutdown."
        with ex ->
            // boundary: Try a forced stop before propagating a smoke failure.
            use cleanup = new CancellationTokenSource(TimeSpan.FromSeconds 5.)

            try
                let! _ = capture cleanup.Token work env executable [ "server"; "stop" ]
                ()
            // boundary: Shutdown may fail if the original error prevented daemon startup.
            with _ ->
                ()

            Runtime.ExceptionServices.ExceptionDispatchInfo.Throw ex
    }
