module Galatea.App.Fixtures

// Shared helpers for App host, tool, and provider tests.

open System
open System.Diagnostics
open System.IO
open System.Net
open System.Net.Sockets
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea.App.Common
open Galatea.App.Transport
open Galatea.App.Backend
open Galatea.Agent
open Expecto

let originFor (store: Store) parent =
    parent
    |> Option.map (fun id ->
        (store.Session id).Value.head
        |> Option.defaultWith (fun () ->
            (store.Append(
                id,
                MessageBody.Assistant
                    {
                        model = "fixture"
                        parts = []
                        calls = []
                        stop = StopReason.Natural
                        usage = Usage.zero
                        reasoning = None
                        native = None
                    },
                DateTimeOffset.UtcNow
            ))
                .message.id))

let listenHttp () =
    let addressInUse =
        SocketException(int SocketError.AddressAlreadyInUse).NativeErrorCode

    let rec bind remaining =
        use probe = new TcpListener(IPAddress.Loopback, 0)
        probe.Start()
        let port = (probe.LocalEndpoint :?> IPEndPoint).Port
        let endpoint = $"http://127.0.0.1:%d{port}/"
        probe.Stop()
        let listener = new HttpListener()

        try
            listener.Prefixes.Add endpoint
            listener.Start()
            listener, endpoint
        with
        | :? HttpListenerException as error when
            remaining > 0
            // HttpListener reports a duplicate prefix as 400 on Unix or ERROR_ALREADY_EXISTS on Windows.
            && (error.ErrorCode = 400 || error.ErrorCode = 183 || error.ErrorCode = addressInUse)
            ->
            listener.Close()
            bind (remaining - 1)
        | _ ->
            listener.Close()
            reraise ()

    bind 15

let ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%O" error

let requireOk label =
    function
    | Ok value -> value
    | Error error -> failtestf "%s failed: %O" label error

let json (value: 'T) = TestJson.text value

let parseJson (raw: string) =
    use doc = JsonDocument.Parse raw
    doc.RootElement.Clone()

let createPrivateDirectory path =
    Directory.CreateDirectory(path, UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute)
    |> ignore

let withDirectorySync prefix (action: string -> 'T) =
    let root = TestPaths.temporaryPath prefix
    createPrivateDirectory root

    try
        action root
    finally
        if Directory.Exists root then
            Directory.Delete(root, true)

let withDirectory prefix (action: string -> Task<'T>) =
    task {
        let root = TestPaths.temporaryPath prefix
        createPrivateDirectory root

        try
            return! action root
        finally
            if Directory.Exists root then
                Directory.Delete(root, true)
    }

let eventually (seconds: float) label predicate =
    task {
        let timer = Stopwatch.StartNew()

        while not (predicate ()) do
            Expect.isLessThan timer.Elapsed (TimeSpan.FromSeconds seconds) ("timeout: " + label)
            do! Task.Delay 20
    }

let internal sharedSocketPath directory =
    BackendDiscovery.socketPath directory |> Result.defaultWith failtest

let internal hasSharedHost directory =
    BackendDiscovery.running directory
    |> Result.defaultWith failtest
    |> Option.isSome

let internal connectSocket (path: string) (cancellation: CancellationToken) =
    task {
        let socket =
            new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

        try
            do! socket.ConnectAsync(UnixDomainSocketEndPoint path, cancellation)
            return new NetworkStream(socket, ownsSocket = true)
        with error ->
            socket.Dispose()
            return raise error
    }

let internal leaveStaleSocket directory =
    let path = sharedSocketPath directory
    let previous = Path.ChangeExtension(path, ".old")

    use socket =
        new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

    socket.Bind(UnixDomainSocketEndPoint previous)
    File.SetUnixFileMode(previous, UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
    File.Move(previous, path)
    path

let internal lockReleased path =
    try
        use held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
        held.CanWrite
    with :? IOException ->
        false

/// In-process backends exercise real tools while model requests use a deterministic local fixture.
let internal services: ServiceFactory =
    fun directory config cancellation ->
        task {
            let! services = Composition.services directory config cancellation

            return
                services
                |> Result.map (fun services ->
                    { services with
                        model =
                            fun _ settings ->
                                {
                                    stream =
                                        fun request onDelta _ ->
                                            let parts =
                                                match request.messages |> List.tryLast with
                                                | Some {
                                                           body = MessageBody.Input(Source.User, parts)
                                                       } ->
                                                    parts
                                                    |> List.choose (function
                                                        | Part.Text value -> Some value
                                                        | _ -> None)
                                                | _ -> []

                                            let text = String.concat "" parts

                                            if text <> "" then
                                                onDelta false text

                                            Task.FromResult(
                                                Ok
                                                    {
                                                        model = settings.model
                                                        parts = if text = "" then [] else [ Part.Text text ]
                                                        calls = []
                                                        reasoning = None
                                                        native = None
                                                        usage = Usage.zero
                                                        stop = StopReason.Natural
                                                    }
                                            )
                                }
                    })
        }

let internal startApp dataDirectory work arguments =
    let info =
        ProcessStartInfo("dotnet", WorkingDirectory = work, UseShellExecute = false)

    // Short-lived diagnostic sockets can disappear while another fixture mounts its offline sandbox.
    info.Environment["DOTNET_EnableDiagnostics"] <- "0"
    info.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Galatea.App.dll"))
    arguments |> List.iter info.ArgumentList.Add
    info.Environment["GALATEA_HOME"] <- dataDirectory
    info.Environment["GALATEA_FIXTURE_KEY"] <- "local-fixture"
    info.RedirectStandardInput <- true
    info.RedirectStandardOutput <- true
    info.RedirectStandardError <- true
    Process.Start info |> Option.ofObj |> Option.get
