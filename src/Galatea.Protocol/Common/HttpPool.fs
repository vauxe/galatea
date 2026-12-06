namespace Galatea.App.Common

open System
open System.Net
open System.Net.Http
open System.Threading
open System.Threading.Tasks
open Galatea

[<NoComparison>]
type private ProxyEntry =
    {
        endpoint: string
        credentials: ICredentials | null
        client: HttpClient
        mutable users: int
    }

type internal HttpPool(makeDirect: unit -> HttpMessageHandler) =
    let gate = Lock()

    let direct =
        lazy (new HttpClient(makeDirect (), Timeout = Timeout.InfiniteTimeSpan))

    let proxies = ResizeArray<ProxyEntry>()
    let overflow = Collections.Generic.HashSet<HttpClient>()
    let capacity = 8
    let mutable disposed = false

    let proxyClient (uri: Uri) (credentials: ICredentials | null) =
        let handler = HttpPool.CreateHandler()
        handler.ConnectTimeout <- TimeSpan.FromSeconds 10.
        let mutable selected = credentials

        handler.Proxy <-
            { new IWebProxy with
                member _.GetProxy _ = uri
                member _.IsBypassed _ = false

                member _.Credentials
                    with get () = selected
                    and set value = selected <- value
            }

        handler.MaxResponseDrainSize <- 0
        new HttpClient(handler, Timeout = Timeout.InfiniteTimeSpan)

    static member CreateHandler() : SocketsHttpHandler =
        new SocketsHttpHandler(
            UseCookies = false,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes 5.
        )

    member _.Use(route: (Uri * (ICredentials | null)) option, action: HttpClient -> Task<'T>) =
        task {
            let client, release =
                Sync.withLock gate (fun () ->
                    ObjectDisposedException.ThrowIf(disposed, "HttpPool")

                    match route with
                    | None -> direct.Value, ignore
                    | Some(uri, credentials) ->
                        let lease entry =
                            entry.users <- entry.users + 1
                            entry.client, (fun () -> Sync.withLock gate (fun () -> entry.users <- entry.users - 1))

                        match
                            proxies
                            |> Seq.tryFind (fun entry ->
                                entry.endpoint = uri.AbsoluteUri
                                && obj.ReferenceEquals(entry.credentials, credentials))
                        with
                        | Some entry -> lease entry
                        | None ->
                            if proxies.Count = capacity then
                                match proxies |> Seq.tryFind (fun entry -> entry.users = 0) with
                                | Some idle ->
                                    proxies.Remove idle |> ignore
                                    idle.client.Dispose()
                                | None -> ()

                            let client = proxyClient uri credentials

                            if proxies.Count = capacity then
                                overflow.Add client |> ignore

                                client,
                                (fun () ->
                                    Sync.withLock gate (fun () ->
                                        if overflow.Remove client then
                                            client.Dispose()))
                            else
                                let entry =
                                    {
                                        endpoint = uri.AbsoluteUri
                                        credentials = credentials
                                        client = client
                                        users = 0
                                    }

                                proxies.Add entry
                                lease entry)

            try
                return! action client
            finally
                release ()
        }

    interface IDisposable with
        member _.Dispose() =
            Sync.withLock gate (fun () ->
                disposed <- true

                if direct.IsValueCreated then
                    direct.Value.Dispose()

                for entry in proxies do
                    entry.client.Dispose()

                proxies.Clear()

                for client in overflow do
                    client.Dispose()

                overflow.Clear())
