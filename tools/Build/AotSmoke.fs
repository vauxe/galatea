module internal AotSmoke

open System
open System.Diagnostics
open System.IO
open System.Net
open System.Security.Cryptography
open System.Text
open System.Threading
open System.Threading.Tasks
open AotProcess
open Galatea

let private socketPath home =
    let realHome =
        HostPaths.resolveRealPath home |> Result.defaultWith (IOException >> raise)

    let direct = Path.Combine(realHome, "server.sock")

    if Encoding.UTF8.GetByteCount direct <= 100 then
        direct
    else
        // The isolated daemon has no XDG_RUNTIME_DIR.
        let digest = SHA256.HashData(Encoding.UTF8.GetBytes realHome)

        let name =
            $"galatea-{UnixFileStatus.geteuid ()}-{Convert.ToHexString(digest, 0, 6)}"

        Path.Combine("/tmp", name, "server.sock")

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
        let server, url = LoopbackHttp.listenHttp ()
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
            Map.ofList [ "PATH", "/usr/bin:/bin"; "HOME", root; "GALATEA_HOME", home; "LC_ALL", "C" ]

        let cli = capture token work env executable

        let prompt flag text =
            task {
                use deadline = CancellationTokenSource.CreateLinkedTokenSource token
                deadline.CancelAfter(TimeSpan.FromSeconds 30.)
                let output = capture deadline.Token work env executable [ flag; text ]
                do! Task.WhenAll(respond server text deadline.Token, output)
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
            let socket = socketPath home
            require (UnixFileStatus.pathStatus socket |> Option.isSome) $"Missing daemon socket at {socket}."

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
            require (UnixFileStatus.pathStatus socket |> Option.isNone) $"Daemon left its socket at {socket}."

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
