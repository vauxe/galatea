module Galatea.App.Fixtures

// Shared helpers for App host, tool, and provider tests.

open Galatea.App.Tools
open System
open System.Diagnostics
open System.IO
open System.Net
open System.Net.Sockets
open System.Runtime.ExceptionServices
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea.App.Common
open Galatea.App.Transport
open Galatea.App.Backend
open Galatea.Agent
open Expecto

let lineageFor (store: Store) parent selector =
    match parent with
    | None -> SessionLineage.Root selector
    | Some id ->
        let origin =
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
                    .message.id)

        SessionLineage.Child(id, origin)

let listenHttp = LoopbackHttp.listenHttp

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

let internal sharedSocketPath directory = Path.Combine(directory, "host.sock")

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
            ExceptionDispatchInfo.Throw error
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

let internal startAppWith executable environment dataDirectory work arguments =
    let info =
        ProcessStartInfo(defaultArg executable "dotnet", WorkingDirectory = work, UseShellExecute = false)

    // Short-lived diagnostic sockets can disappear while another fixture mounts its offline sandbox.
    info.Environment["DOTNET_EnableDiagnostics"] <- "0"

    if Option.isNone executable then
        info.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Galatea.App.dll"))

    arguments |> List.iter info.ArgumentList.Add
    info.Environment["GALATEA_HOME"] <- dataDirectory
    info.Environment["GALATEA_FIXTURE_KEY"] <- "local-fixture"

    for name, value in environment do
        info.Environment[name] <- value

    info.RedirectStandardInput <- true
    info.RedirectStandardOutput <- true
    info.RedirectStandardError <- true
    Process.Start info |> Option.ofObj |> Option.get

let internal startApp dataDirectory work arguments =
    startAppWith None [] dataDirectory work arguments

let internal fixedToolCatalog snapshot : ToolSet =
    {
        snapshot = fun () -> snapshot
        getNotices = fun () -> []
        loadedMcp = fun () -> []
        reload = fun _ _ _ -> Task.FromResult(Error "Live MCP and Skills reload is unavailable.")
        close = fun () -> Task.CompletedTask
    }
