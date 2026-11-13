namespace Galatea.App

open System
open System.IO
open System.Net.Http
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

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

    type UnauthorizedAction =
        | RecordRejection
        | RecoverRejection

    // Authorization and its 401 marker belong to the same HTTP request. Keeping them together prevents a concurrent
    // credential rotation from marking a different request's bearer as rejected.
    type RequestAuthorization =
        { headers: (string * string) list
          onUnauthorized: (UnauthorizedAction -> Threading.CancellationToken -> Task<bool>) option }

    type RequestAuthorizer = Threading.CancellationToken -> Task<RequestAuthorization>

    // HTTP and WebSocket share one recovery allowance, including transport fallback.
    // Only an explicit rejection can resend a request here; streaming/network failures belong to Runtime.
    let withAuthorizationRecovery (authorize: RequestAuthorizer) send (cancellation: Threading.CancellationToken) =
        let rec observation canRecover =
            task {
                cancellation.ThrowIfCancellationRequested()
                let! authorization = authorize cancellation

                try
                    return! send authorization
                with ProviderErrors.Failure(error, ExecutionEvidence.NotStarted, _) as failure when
                    error.kind = ProviderErrorKind.Authentication ->
                    cancellation.ThrowIfCancellationRequested()

                    match authorization.onUnauthorized with
                    | Some recover ->
                        let! recovered = recover (if canRecover then RecoverRejection else RecordRejection) cancellation

                        cancellation.ThrowIfCancellationRequested()

                        if canRecover && recovered then
                            return! observation false
                        else
                            return raise failure
                    | None -> return raise failure
            }

        observation true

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
        (authorization: RequestAuthorization)
        body
        (cancellation: Threading.CancellationToken)
        =
        task {
            try
                let content = new ByteArrayContent(Utf8.encode body)
                content.Headers.ContentType <- Headers.MediaTypeHeaderValue("application/json", "utf-8")
                use request = new HttpRequestMessage(HttpMethod.Post, url, Content = content)

                for name, value in authorization.headers do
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

    let readSse
        maxResponseBytes
        url
        (authorization: RequestAuthorization)
        body
        onData
        finish
        (cancellation: Threading.CancellationToken)
        =
        task {
            use! response =
                sendOnce
                    maxResponseBytes
                    url
                    { authorization with
                        headers = ("Accept", "text/event-stream") :: authorization.headers }
                    body
                    cancellation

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
