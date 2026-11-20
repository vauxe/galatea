namespace Galatea.App

open System
open System.IO
open System.Net.Http
open System.Threading.Tasks

module ProviderHttp =

    // Provider POSTs do not legitimately redirect. Following a 3xx could forward the request body and custom
    // authorization headers to another origin. Automatic response decompression matches ordinary HTTP clients.
    let internal http =
        new HttpClient(
            new SocketsHttpHandler(
                PooledConnectionLifetime = TimeSpan.FromMinutes 2.0,
                ConnectTimeout = TimeSpan.FromSeconds 10.0,
                AllowAutoRedirect = false,
                UseCookies = false,
                AutomaticDecompression = Net.DecompressionMethods.All
            ),
            Timeout = Threading.Timeout.InfiniteTimeSpan
        )

    /// Produces the headers for one provider request, including any credential refresh.
    type RequestAuthorizer = Threading.CancellationToken -> Task<(string * string) list>

    let private failureDetails maxResponseBytes (content: HttpContent) cancellation =
        task {
            try
                return! HttpBody.readUtf8 maxResponseBytes content cancellation
            with
            | :? OperationCanceledException when cancellation.IsCancellationRequested ->
                return raise (OperationCanceledException cancellation)
            | :? HttpRequestException
            | :? IOException
            | :? InvalidDataException
            | :? TaskCanceledException -> return ""
        }

    let private sendOnce
        maxResponseBytes
        (url: string)
        (headers: (string * string) list)
        body
        (cancellation: Threading.CancellationToken)
        =
        task {
            try
                let content = new ByteArrayContent(Utf8.encode body)
                content.Headers.ContentType <- Headers.MediaTypeHeaderValue("application/json", "utf-8")
                use request = new HttpRequestMessage(HttpMethod.Post, url, Content = content)

                for name, value in headers do
                    let valid = value |> Seq.forall (fun c -> c >= '\u0020' && c <= '\u007e')

                    if
                        String.IsNullOrWhiteSpace name
                        || not valid
                        || not (request.Headers.TryAddWithoutValidation(name, value))
                    then
                        invalidOp $"provider authorization produced an invalid HTTP header '%s{name}'"

                let! response = http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation)

                if response.IsSuccessStatusCode then
                    return response
                else
                    use failed = response
                    let! details = failureDetails maxResponseBytes failed.Content cancellation
                    return raise (ProviderErrors.statusFailure failed details)
            with :? TaskCanceledException when cancellation.IsCancellationRequested ->
                return raise (OperationCanceledException cancellation)
        }

    /// Parses each SSE data payload once and passes the object to `onEvent`. `[DONE]` ends the stream.
    let readSse
        maxResponseBytes
        url
        (headers: (string * string) list)
        body
        (onEvent: Text.Json.JsonElement -> bool)
        finish
        (cancellation: Threading.CancellationToken)
        =
        task {
            use! response = sendOnce maxResponseBytes url (("Accept", "text/event-stream") :: headers) body cancellation

            let onData raw =
                raw <> "[DONE]" && onEvent (ProviderJson.parse raw)

            try
                match response.Content.Headers.ContentType |> Option.ofObj with
                | Some contentType when contentType.MediaType = "application/json" ->
                    let! body = HttpBody.readUtf8 maxResponseBytes response.Content cancellation
                    onData body |> ignore
                | _ -> do! HttpBody.readSse maxResponseBytes response.Content onData cancellation

                return finish ()
            with
            | :? OperationCanceledException when cancellation.IsCancellationRequested ->
                return raise (OperationCanceledException cancellation)
            | failure -> return raise (ProviderErrors.enrich response failure)
        }
