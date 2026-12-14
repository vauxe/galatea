namespace Galatea.Engine

open System
open System.Net
open System.Threading
open System.Threading.Tasks

[<NoEquality; NoComparison>]
type WebFetchRequest =
    {
        url: string
        timeoutMs: int option
        maxInlineBytes: int
        filesDir: string option
        allowedHost: (Uri -> bool) option
    }

[<NoComparison>]
type WebFetchResult =
    {
        finalUri: Uri
        statusCode: int
        content: string
        truncated: bool
        spillId: string option
    }

module Web =
    open System.IO
    open Galatea
    open System.Net.Http
    open System.Net.Sockets

    let isAllowedPublicIp (ip: IPAddress) =
        let b = ip.GetAddressBytes()

        match ip.AddressFamily with
        | AddressFamily.InterNetwork ->
            match int b[0], int b[1], int b[2] with
            | (0 | 10 | 127), _, _
            | 169, 254, _
            | 192, 0, (0 | 2)
            | 192, 88, 99
            | 192, 168, _
            | 198, (18 | 19), _
            | 198, 51, 100
            | 203, 0, 113 -> false
            | 100, n, _ when n >= 64 && n <= 127 -> false
            | 172, n, _ when n >= 16 && n <= 31 -> false
            | n, _, _ -> n < 224
        | AddressFamily.InterNetworkV6 when ip.ScopeId = 0L && b[0] &&& 0xe0uy = 0x20uy ->
            let word i = (int b[i] <<< 8) ||| int b[i + 1]

            match word 0, word 2 with
            | 0x2002, _
            | 0x2001, (0 | 0xdb8) -> false
            | 0x2001, 2 when word 4 = 0 -> false
            | 0x2001, n when n >= 0x10 && n <= 0x2f -> false
            | 0x3fff, n when n < 0x1000 -> false
            | _ -> true
        | _ -> false

    let isHostAllowlisted (allowlist: string list) (uri: Uri) =
        if not uri.IsAbsoluteUri || (uri.Scheme <> "http" && uri.Scheme <> "https") then
            false
        else
            let host = uri.IdnHost.TrimEnd '.'

            let matches (entry: string) =
                let entry = entry.TrimEnd '.'

                if entry.StartsWith(".", StringComparison.Ordinal) then
                    host.EndsWith(entry, StringComparison.OrdinalIgnoreCase)
                else
                    entry <> "" && host.Equals(entry, StringComparison.OrdinalIgnoreCase)

            host <> "" && List.exists matches allowlist

    let private sanitize (uri: Uri) =
        if (uri.Scheme <> "http" && uri.Scheme <> "https") || uri.Host = "" then
            Error "Expected an HTTP or HTTPS URL."
        else
            try
                Ok(UriBuilder(uri, UserName = "", Password = "").Uri)
            with :? UriFormatException ->
                Error "Invalid URL."

    let sanitizeUri (rawUrl: string) =
        match Uri.TryCreate(rawUrl, UriKind.Absolute) with
        | true, uri -> sanitize (nonNull uri)
        | false, _ -> Error "Invalid URL."

    let resolveRedirect (current: Uri) (location: string) =
        match Uri.TryCreate(current, location) with
        | true, uri when current.Scheme = "https" && (nonNull uri).Scheme = "http" -> Error "Refused HTTPS downgrade."
        | true, uri when not (String.IsNullOrWhiteSpace location) -> sanitize (nonNull uri)
        | _ -> Error "Invalid redirect location."

    let private connect allowed deadlineAt (context: SocketsHttpConnectionContext) (ct: CancellationToken) =
        ValueTask<Stream>(
            task {
                let target = context.DnsEndPoint
                let! addresses = Dns.GetHostAddressesAsync(target.Host, ct)

                if addresses.Length = 0 || not (Array.forall allowed addresses) then
                    raise (HttpRequestException "Refused non-public address.")

                let mutable connected = None

                for i in 0 .. addresses.Length - 1 do
                    if connected.IsNone then
                        ct.ThrowIfCancellationRequested()
                        let address = addresses[i]

                        try
                            let socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp)

                            try
                                let endpoint = IPEndPoint(address, target.Port)
                                let left = addresses.Length - i

                                if left = 1 then
                                    do! socket.ConnectAsync(endpoint, ct)
                                else
                                    use attempt = CancellationTokenSource.CreateLinkedTokenSource ct
                                    let share = (deadlineAt - Environment.TickCount64) / int64 left
                                    attempt.CancelAfter(int (Math.Clamp(share, 1L, 3000L)))
                                    do! socket.ConnectAsync(endpoint, attempt.Token)

                                connected <- Some(new NetworkStream(socket, true) :> Stream)
                            finally
                                if connected.IsNone then
                                    socket.Dispose()
                        with
                        | :? OperationCanceledException when not ct.IsCancellationRequested -> ()
                        | :? SocketException -> ()

                return
                    connected
                    |> Option.defaultWith (fun () -> raise (HttpRequestException "Connection failed."))
            }
        )

    let private bodyLimit = 2 * 1024 * 1024

    let private readBody (request: WebFetchRequest) uri (response: HttpResponseMessage) (ct: CancellationToken) =
        task {
            if response.Content.Headers.ContentLength.GetValueOrDefault() > int64 bodyLimit then
                return Error "Response exceeds 2 MiB."
            else
                use! stream = response.Content.ReadAsStreamAsync ct
                use body = new MemoryStream()
                let buf = Array.zeroCreate<byte> 16384
                let mutable reading = true

                while reading && body.Length <= int64 bodyLimit do
                    let! n =
                        stream.ReadAsync(buf.AsMemory(0, min buf.Length (bodyLimit + 1 - int body.Length)), ct)

                    if n = 0 then reading <- false else body.Write(buf, 0, n)

                if body.Length > int64 bodyLimit then
                    return Error "Response exceeds 2 MiB."
                else
                    let count = min (max 0 request.maxInlineBytes) (int body.Length)
                    let truncated = count < int body.Length
                    let bytes = body.GetBuffer()

                    let spillId =
                        match request.filesDir with
                        | Some dir when truncated ->
                            let id = $"web-{Guid.NewGuid():N}.txt"
                            Directory.CreateDirectory dir |> ignore
                            UnixFileStatus.atomicWrite (Path.Combine(dir, id)) false (fun file -> body.WriteTo file)
                            Some id
                        | _ -> None

                    // Very small caller budgets may not fit even the pointer itself.
                    let suffix =
                        spillId
                        |> Option.map Spill.pointer
                        |> Option.filter (fun text -> text.Length <= count)
                        |> Option.defaultValue ""

                    let inlineLength =
                        if truncated then
                            Process.utf8PrefixLength bytes (count - suffix.Length)
                        else
                            count

                    return
                        Ok
                            {
                                finalUri = uri
                                statusCode = int response.StatusCode
                                content = Process.outputEncoding.GetString(bytes, 0, inlineLength) + suffix
                                truncated = truncated
                                spillId = spillId
                            }
        }

    let internal fetchWith ipValidator (request: WebFetchRequest) (ct: CancellationToken) =
        task {
            use deadline = CancellationTokenSource.CreateLinkedTokenSource ct
            let timeout = max 0 (defaultArg request.timeoutMs 15000)
            let deadlineAt = Environment.TickCount64 + int64 timeout
            deadline.CancelAfter timeout

            use handler =
                new SocketsHttpHandler(
                    UseProxy = false,
                    UseCookies = false,
                    AllowAutoRedirect = false,
                    MaxResponseDrainSize = 0,
                    PooledConnectionLifetime = TimeSpan.Zero,
                    ConnectCallback = Func<_, _, _>(connect ipValidator deadlineAt)
                )

            use client = new HttpClient(handler, false, Timeout = Timeout.InfiniteTimeSpan)
            let mutable target = sanitizeUri request.url
            let mutable hops = 0
            let mutable result = None

            try
                while result.IsNone do
                    match target with
                    | Error msg -> result <- Some(Error msg)
                    | Ok uri when request.allowedHost |> Option.exists (fun check -> not (check uri)) ->
                        result <- Some(Error "Host is not allowlisted.")
                    | Ok uri ->
                        use! response =
                            client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, deadline.Token)

                        match int response.StatusCode with
                        | 301
                        | 302
                        | 303
                        | 307
                        | 308 ->
                            match response.Headers.Location with
                            | null -> target <- Error "Redirect missing Location."
                            | _ when hops >= 5 -> target <- Error "Too many redirects."
                            | location ->
                                hops <- hops + 1
                                target <- resolveRedirect uri location.OriginalString
                        | _ ->
                            let! body = readBody request uri response deadline.Token
                            result <- Some body

                return result.Value
            with
            | :? OperationCanceledException when not ct.IsCancellationRequested -> return Error "Fetch timed out."
            | :? HttpRequestException
            | :? SocketException
            | :? IOException
            | :? UnauthorizedAccessException
            | :? ArgumentException
            | :? FormatException as ex -> return Error ex.Message
        }

    let fetch request ct = fetchWith isAllowedPublicIp request ct
