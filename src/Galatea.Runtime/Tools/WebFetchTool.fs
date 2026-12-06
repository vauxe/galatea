namespace Galatea.App.Tools

open System
open System.IO
open System.Net
open System.Net.Http
open System.Net.Sockets
open System.Text
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Galatea.Agent
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow

module internal WebFetchTool =
    let private maxRedirects = 5
    let private maxBytes = 5L * 1024L * 1024L
    let private timeout = TimeSpan.FromSeconds 30.

    let rec isPublicAddress (ip: IPAddress) =
        if ip.IsIPv4MappedToIPv6 then
            isPublicAddress (ip.MapToIPv4())
        else
            let bytes = ip.GetAddressBytes()

            match ip.AddressFamily with
            | AddressFamily.InterNetwork ->
                match bytes[0], bytes[1], bytes[2] with
                | (0uy | 10uy | 127uy), _, _
                | 169uy, 254uy, _
                | 192uy, 168uy, _
                | 192uy, 0uy, (0uy | 2uy)
                | 192uy, 88uy, 99uy
                | 198uy, (18uy | 19uy), _
                | 198uy, 51uy, 100uy
                | 203uy, 0uy, 113uy -> false
                | 100uy, second, _ when second >= 64uy && second <= 127uy -> false
                | 172uy, second, _ when second >= 16uy && second <= 31uy -> false
                | first, _, _ -> first < 224uy
            | AddressFamily.InterNetworkV6 ->
                bytes[0] &&& 0xe0uy = 0x20uy
                && not (bytes[0] = 0x20uy && bytes[1] = 0x02uy)
                && not (
                    bytes[0] = 0x20uy
                    && bytes[1] = 0x01uy
                    && (bytes[2] <= 1uy || (bytes[2] = 0x0duy && bytes[3] = 0xb8uy))
                )
                && not (bytes[0] = 0x3fuy && bytes[1] = 0xffuy && bytes[2] &&& 0xf0uy = 0uy)
                && ip.ScopeId = 0L
            | _ -> false

    let private publicHost (host: string) =
        host <> ""
        && host <> "localhost"
        && not (
            List.exists
                (fun (suffix: string) -> host.EndsWith(suffix, StringComparison.Ordinal))
                [ ".localhost"; ".local"; ".internal" ]
        )

    let resolvePublic (resolve: string -> CancellationToken -> Task<IPAddress array>) (host: string) cancellation =
        task {
            let host = host.Trim('[', ']').TrimEnd('.').ToLowerInvariant()

            if not (publicHost host) then
                return Error "The requested hostname is local."
            else
                let! addresses =
                    match IPAddress.TryParse host with
                    | true, NonNull ip -> Task.FromResult [| ip |]
                    | _ -> resolve host cancellation

                if addresses.Length = 0 || not (Array.forall isPublicAddress addresses) then
                    return Error "The hostname must resolve exclusively to public IP addresses."
                else
                    return Ok addresses
        }

    let rec private connectAddress (cancellation: CancellationToken) port (addresses: IPAddress array) index =
        task {
            cancellation.ThrowIfCancellationRequested()
            let candidate = addresses[index]

            let ip =
                if candidate.IsIPv4MappedToIPv6 then
                    candidate.MapToIPv4()
                else
                    candidate

            let! connection =
                task {
                    let socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                    let mutable connected = false

                    try
                        try
                            do! socket.ConnectAsync(IPEndPoint(ip, port), cancellation)
                            let stream = new NetworkStream(socket, ownsSocket = true)
                            connected <- true
                            return Some(stream :> Stream)
                        with :? SocketException when index + 1 < addresses.Length ->
                            return None
                    finally
                        if not connected then
                            socket.Dispose()
                }

            match connection with
            | Some stream -> return stream
            | None -> return! connectAddress cancellation port addresses (index + 1)
        }

    let directHandler resolve =
        let handler = HttpPool.CreateHandler()
        handler.ConnectTimeout <- TimeSpan.FromSeconds 10.
        handler.UseProxy <- false

        let connect (context: SocketsHttpConnectionContext) (cancellation: CancellationToken) =
            task {
                let endpoint = context.DnsEndPoint

                let! resolved = resolvePublic resolve endpoint.Host cancellation

                match resolved with
                | Error reason -> return raise (HttpRequestException reason)
                | Ok addresses -> return! connectAddress cancellation endpoint.Port addresses 0
            }

        handler.ConnectCallback <- fun context cancellation -> ValueTask<Stream>(connect context cancellation)
        handler :> HttpMessageHandler

    type Pool(makeDirect) =
        let http = new HttpPool(makeDirect)
        let slots = Channel.CreateBounded<byte>(4)

        do
            for _ in 1..4 do
                slots.Writer.TryWrite(0uy) |> ignore

        member _.Use(route, action) = http.Use(route, action)

        member _.ResolveProxyRoute(proxy: IWebProxy, url, cancellation: CancellationToken) =
            // Resolve outside SocketsHttpHandler: it can recover from selector errors by connecting directly.
            let lookup () =
                try
                    cancellation.ThrowIfCancellationRequested()

                    try
                        if proxy.IsBypassed url then
                            None
                        else
                            proxy.GetProxy url
                            |> Option.ofObj
                            |> Option.filter ((<>) url)
                            |> Option.map (fun uri -> uri, proxy.Credentials)
                    // boundary: The system proxy selector is external and any lookup failure must fail this hop.
                    with failure ->
                        raise (HttpRequestException("Proxy selection failed: " + failure.Message, failure))
                finally
                    slots.Writer.TryWrite(0uy) |> ignore


            task {
                let! _ = slots.Reader.ReadAsync cancellation
                // A synchronous selector holds its slot until it returns, even if its caller cancels.
                let pending = Task.Run(lookup)

                pending.ContinueWith(
                    (fun (failed: Task<_>) -> failed.Exception |> ignore),
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted
                    ||| TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default
                )
                |> ignore

                let! endpoint = pending.WaitAsync cancellation
                cancellation.ThrowIfCancellationRequested()
                return endpoint
            }

        interface IDisposable with
            member _.Dispose() =
                slots.Writer.TryComplete() |> ignore
                let mutable slot = 0uy

                while slots.Reader.TryRead(&slot) do
                    ()

                (http :> IDisposable).Dispose()

    let private validate raw =
        match Permissions.tryHttpUri raw with
        | Some uri ->
            let host = Permissions.urlHost uri

            if not (publicHost host) then
                Error "The requested hostname is local."
            else
                match IPAddress.TryParse(host.Trim('[', ']')) with
                | true, NonNull ip when not (isPublicAddress ip) -> Error "The requested IP address is not public."
                | _ -> Ok uri
        | None -> Error "A valid HTTP or HTTPS URL without user information is required."

    let private parse arguments =
        result {
            let! root = ToolJson.parseObject [ "url"; "max_chars" ] arguments
            let! raw = ToolJson.requiredString root "url"
            let! url = validate raw
            let! maximum = ToolJson.optionalInt root "max_chars" 1_000 100_000
            return url, defaultArg maximum 30_000
        }

    let private redirect (decision: Settings -> Uri -> Decision) (settings: Settings) (current: Uri) (location: Uri) =
        result {
            let original = location.OriginalString

            let! next =
                if location.IsAbsoluteUri then
                    validate original
                elif original.StartsWith("//", StringComparison.Ordinal) then
                    validate (current.Scheme + ":" + original)
                elif original.Contains '\\' then
                    Error "The redirect URL contains an invalid path."
                else
                    match Uri.TryCreate(current, location) with
                    | true, NonNull next -> validate next.AbsoluteUri
                    | _ -> Error "The redirect URL is invalid."

            do! check (current.Scheme <> "https" || next.Scheme = "https") "Redirect from HTTPS to HTTP is blocked."

            let defaultUpgrade =
                current.Scheme = "http"
                && next.Scheme = "https"
                && current.IsDefaultPort
                && next.IsDefaultPort

            let changesAuthority =
                Permissions.urlHost next <> Permissions.urlHost current
                || (next.Port <> current.Port && not defaultUpgrade)

            let sameDestination =
                next.AbsolutePath.TrimEnd('/') = current.AbsolutePath.TrimEnd('/')
                && next.Query = current.Query

            // Auto distinguishes an explicit ask rule from the mode default.
            let mode =
                if settings.mode = PermissionMode.Bypass then
                    PermissionMode.Bypass
                else
                    PermissionMode.Auto

            let decide = decision { settings with mode = mode }

            match decide next with
            | Decision.Deny reason -> return! Error reason
            | Decision.Allow -> return next
            | _ when changesAuthority -> return! Error "The redirect destination needs an explicit allow decision."
            | Decision.Ask -> return! Error "The redirect destination requires permission approval."
            | Decision.Classify ->
                if
                    decide current = Decision.Allow
                    || (settings.mode = PermissionMode.Auto && not sameDestination)
                then
                    return! Error "The redirect destination requires permission approval."
                else
                    return next
        }

    let private content (response: HttpResponseMessage) (url: Uri) maximum cancellation =
        task {
            let contentType = response.Content.Headers.ContentType |> Option.ofObj

            let media =
                contentType
                |> Option.bind (fun value -> Option.ofObj value.MediaType)
                |> Option.defaultValue ""

            let normalized = media.ToLowerInvariant()

            let isText =
                normalized = ""
                || normalized.StartsWith("text/", StringComparison.Ordinal)
                || List.contains normalized [ "application/json"; "application/xml"; "application/xhtml+xml" ]
                || normalized.EndsWith("+json", StringComparison.Ordinal)
                || normalized.EndsWith("+xml", StringComparison.Ordinal)

            if not isText then
                return Error $"Unsupported content type: %s{media}."
            elif response.Content.Headers.ContentLength.GetValueOrDefault() > maxBytes then
                return Error "The response exceeds the 5 MiB limit."
            else
                use! stream = response.Content.ReadAsStreamAsync cancellation

                let! bytes =
                    BoundedIO.readStream
                        maxBytes
                        (fun () -> InvalidDataException "The response exceeds the 5 MiB limit.")
                        cancellation
                        stream

                if bytes.AsSpan().Contains 0uy then
                    return Error "The response contains binary data."
                else
                    let charset =
                        contentType
                        |> Option.bind (fun value -> Option.ofObj value.CharSet)
                        |> Option.defaultValue ""
                        |> fun value -> value.Trim().Trim('"').Trim()

                    let body =
                        if charset = "" then
                            Utf8.decode bytes
                        else
                            let encoding =
                                Encoding.GetEncoding(
                                    charset,
                                    EncoderFallback.ExceptionFallback,
                                    DecoderFallback.ExceptionFallback
                                )

                            encoding.GetString bytes

                    let body = body.TrimStart '\uFEFF'

                    let shown =
                        if normalized = "text/html" || normalized = "application/xhtml+xml" then
                            HtmlToMarkdown.convert url body
                        else
                            body

                    let shown = HtmlToMarkdown.bound maximum shown
                    let label = if media = "" then "unspecified" else media

                    return
                        Ok
                            $"URL: %s{url.AbsoluteUri}\nStatus: %d{int response.StatusCode}\nContent-Type: %s{label}\n\n%s{shown}"
        }

    let rec private fetch
        (pool: Pool)
        proxy
        checkRedirect
        settings
        maximum
        (cancellation: CancellationToken)
        redirects
        (url: Uri)
        =
        task {
            let! step =
                task {
                    let! route = pool.ResolveProxyRoute(proxy, url, cancellation)

                    return!
                        pool.Use(
                            route,
                            fun client ->
                                task {
                                    use request = new HttpRequestMessage(HttpMethod.Get, url)

                                    request.Headers.Accept.ParseAdd(
                                        "text/markdown, text/html;q=0.9, text/plain;q=0.8, application/json;q=0.7"
                                    )

                                    use! response =
                                        client.SendAsync(
                                            request,
                                            HttpCompletionOption.ResponseHeadersRead,
                                            cancellation
                                        )

                                    match int response.StatusCode with
                                    | 301
                                    | 302
                                    | 303
                                    | 307
                                    | 308 when redirects = maxRedirects ->
                                        return Error "The redirect limit was reached."
                                    | 301
                                    | 302
                                    | 303
                                    | 307
                                    | 308 ->
                                        match response.Headers.Location with
                                        | null -> return Error "The redirect has no valid Location header."
                                        | location ->
                                            return redirect checkRedirect settings url location |> Result.map Choice1Of2
                                    | _ when response.IsSuccessStatusCode ->
                                        let! result = content response url maximum cancellation
                                        return Result.map Choice2Of2 result
                                    | status -> return Error $"HTTP %d{status} from %s{url.AbsoluteUri}."
                                }
                        )
                }

            match step with
            | Error reason -> return Outcome.Failed reason
            | Ok(Choice1Of2 next) ->
                return! fetch pool proxy checkRedirect settings maximum cancellation (redirects + 1) next
            | Ok(Choice2Of2 text) ->
                cancellation.ThrowIfCancellationRequested()
                return Outcome.Returned [ Part.Text text ]
        }

    let createWith pool proxy checkRedirect : ToolAdapter =
        let run (context: ToolContext) arguments (cancellation: CancellationToken) =
            task {
                match parse arguments with
                | Error reason -> return Outcome.Failed reason
                | Ok(url, maximum) ->
                    use deadline = CancellationTokenSource.CreateLinkedTokenSource cancellation
                    deadline.CancelAfter timeout

                    try
                        return! fetch pool proxy checkRedirect context.settings maximum deadline.Token 0 url
                    with
                    | :? OperationCanceledException when not cancellation.IsCancellationRequested ->
                        return Outcome.Failed "The web request timed out."
                    | :? InvalidDataException
                    | :? IOException
                    | :? HttpRequestException
                    | :? ArgumentException
                    | :? NotSupportedException as failure -> return Outcome.Failed failure.Message
            }

        {
            spec =
                {
                    name = "web_fetch"
                    description = "Read an HTTP or HTTPS page or textual response. HTML is converted to Markdown."
                    schema =
                        """{"type":"object","properties":{"url":{"type":"string"},"max_chars":{"type":"integer","minimum":1000,"maximum":100000}},"required":["url"],"additionalProperties":false}"""
                }
            source = ToolSource.Local "Galatea"
            kind = ToolKind.ReadWithoutWorkspace
            inlineWait = fun _ -> ToolInlineWait.milliseconds (uint32 timeout.TotalMilliseconds)
            target = fun _ arguments -> parse arguments |> Result.map (fun (url, _) -> Target.Url url.AbsoluteUri)
            run = fun context arguments ct -> run context arguments ct |> ToolResult.fromTask
        }

    let createPool () =
        new Pool(fun () -> directHandler (fun host ct -> Dns.GetHostAddressesAsync(host, ct)))
