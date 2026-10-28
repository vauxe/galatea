namespace Galatea.App

open System
open System.IO
open System.Net.Http
open System.Text.Json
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

    // Credential failures and explicit 401 rejections; transport uncertainty uses different outcomes.
    exception ProviderUnauthorized of string

    exception private ProviderHttpRefused of string
    exception ProviderTooLarge of string
    exception private ProviderHttpRetryAfter of TimeSpan * string

    let private errorObject (root: JsonElement) =
        let field name (value: JsonElement) =
            if value.ValueKind <> JsonValueKind.Object then
                None
            else
                match value.TryGetProperty(name: string) with
                | true, found when found.ValueKind = JsonValueKind.Object -> Some found
                | _ -> None

        field "error" root
        |> Option.orElseWith (fun () -> field "response" root |> Option.bind (field "error"))
        |> Option.orElseWith (fun () ->
            if
                root.ValueKind = JsonValueKind.Object
                && JsonValue.optionalString root "type" = Some "error"
            then
                Some root
            else
                None)

    // Match native error fields, never a diagnostic that merely mentions a limit.
    // Messages shape: https://platform.claude.com/docs/en/build-with-claude/context-windows
    let private contextError error =
        let text name = JsonValue.optionalString error name

        text "code" = Some "context_length_exceeded"
        || (text "type" = Some "invalid_request_error"
            && (text "message"
                |> Option.exists (fun message ->
                    message.Equals("prompt is too long", StringComparison.OrdinalIgnoreCase)
                    || message.StartsWith("prompt is too long:", StringComparison.OrdinalIgnoreCase))))

    let responseStatus root =
        ProviderJson.count root "status"
        |> Option.orElseWith (fun () -> ProviderJson.count root "status_code")

    // Bound fields separately so a long message cannot hide code, parameter, or usage recovery.
    let private errorDetail error =
        let fields =
            [ "code"; "type"; "param" ]
            |> List.choose (fun name ->
                JsonValue.optionalString error name
                |> Option.map (fun value -> name + "=" + UnicodeText.prefixScalars 128 value))
            |> String.concat " "

        let usage =
            if JsonValue.optionalString error "code" = Some "subscription_sharing_usage_limit_exceeded" then
                " Manage usage: https://chatgpt.com/settings/usage."
            else
                ""

        let message =
            JsonValue.optionalString error "message"
            |> Option.defaultValue "Provider returned an error."
            |> UnicodeText.prefixScalars 300

        fields + usage + ": " + message

    let checkResponseError root =
        errorObject root
        |> Option.iter (fun error ->
            let detail = errorDetail error
            let code = JsonValue.optionalString error "code" |> Option.defaultValue ""

            if
                code.StartsWith("subscription_sharing_", StringComparison.Ordinal)
                || code.StartsWith("chatpass_v2_", StringComparison.Ordinal)
            then
                raise (ProviderHttpRefused detail)
            elif contextError error then
                raise (ProviderTooLarge detail)
            elif
                List.contains
                    (JsonValue.optionalString error "type" |> Option.defaultValue "")
                    [ "overloaded_error"
                      "api_error"
                      "rate_limit_error"
                      "server_error"
                      "service_unavailable_error" ]
                || List.contains
                    (JsonValue.optionalString error "code" |> Option.defaultValue "")
                    [ "rate_limit_exceeded"; "server_error"; "slow_down"; "server_is_overloaded" ]
                || (responseStatus root
                    |> Option.exists (fun status ->
                        status = 408L
                        || status = 425L
                        || status = 429L
                        || (status >= 500L && status <= 599L)))
            then
                raise (ProviderHttpRetryAfter(TimeSpan.FromSeconds 1.0, detail))
            else
                raise (JsonValue.InvalidJson detail))

    let captureOutcome
        (limits: ContentLimits)
        (cancellation: Threading.CancellationToken)
        (call: unit -> Task<TurnResponse>)
        : Task<CallOutcome<TurnResponse>> =
        let problem value =
            Problem.create (
                Content.text limits (UnicodeText.prefixScalars 1024 value)
                |> ProviderJson.require
            )

        task {
            try
                let! response = call ()
                return CallOutcome.Returned response
            with
            | :? OperationCanceledException when cancellation.IsCancellationRequested ->
                return raise (OperationCanceledException cancellation)
            | ProviderTooLarge detail ->
                return CallOutcome.Refused(Problem.tooLarge (Content.text limits detail |> ProviderJson.require))
            | ProviderUnauthorized detail -> return CallOutcome.Refused(problem detail)
            | ProviderHttpRefused detail -> return CallOutcome.Refused(problem detail)
            | ProviderHttpRetryAfter(delay, detail) ->
                return
                    CallOutcome.Refused(
                        problem
                            $"Provider temporarily rejected the request. Suggested retry delay: %g{delay.TotalSeconds} seconds. %s{detail}"
                    )
            | ProviderJson.InvalidRequest detail -> return CallOutcome.Refused(problem detail)
            | JsonValue.InvalidJson detail -> return CallOutcome.Failed(problem detail)
            | :? JsonException as failure -> return CallOutcome.Failed(problem failure.Message)
            | :? InvalidDataException as failure -> return CallOutcome.Failed(problem failure.Message)
            | :? HttpRequestException as failure -> return CallOutcome.Indeterminate(problem failure.Message)
            | :? Net.WebSockets.WebSocketException as failure ->
                return CallOutcome.Indeterminate(problem failure.Message)
            | :? IOException as failure -> return CallOutcome.Indeterminate(problem failure.Message)
            | :? TimeoutException as failure -> return CallOutcome.Indeterminate(problem failure.Message)
            | :? OperationCanceledException as failure -> return CallOutcome.Indeterminate(problem failure.Message)
        }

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
                with ProviderUnauthorized _ as failure ->
                    cancellation.ThrowIfCancellationRequested()

                    match authorization.onUnauthorized with
                    | Some recover ->
                        let action = if canRecover then RecoverRejection else RecordRejection
                        let! recovered = recover action cancellation
                        cancellation.ThrowIfCancellationRequested()

                        if canRecover && recovered then
                            return! observation false
                        else
                            return raise failure
                    | None -> return raise failure
            }

        observation true

    let private retryDelay (response: HttpResponseMessage) =
        match response.Headers.RetryAfter |> Option.ofObj with
        | Some retry when retry.Delta.HasValue -> max TimeSpan.Zero retry.Delta.Value
        | Some retry when retry.Date.HasValue -> max TimeSpan.Zero (retry.Date.Value - DateTimeOffset.UtcNow)
        | _ -> TimeSpan.FromSeconds 1.0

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

    let internal statusFailure (response: HttpResponseMessage) details =
        let code = int response.StatusCode

        let requestId =
            [ "x-request-id"; "openai-request-id" ]
            |> List.tryPick (fun name ->
                match response.Headers.TryGetValues name with
                | true, values -> nonNull values |> Seq.tryHead
                | _ -> None)
            |> Option.map (fun value -> " request_id=" + UnicodeText.prefixScalars 100 value)
            |> Option.defaultValue ""

        let fallback () =
            UnicodeText.prefixScalars 300 details, false

        let detail, tooLarge =
            try
                use parsed = JsonDocument.Parse(details: string)

                match errorObject parsed.RootElement with
                | Some error -> errorDetail error, contextError error
                | None -> fallback ()
            with
            | :? JsonException
            | JsonValue.InvalidJson _ -> fallback ()

        let message = sprintf "provider HTTP %d%s: %s" code requestId detail

        if code = 401 then
            ProviderUnauthorized message
        elif code = 413 || (code = 400 && tooLarge) then
            ProviderTooLarge message
        elif code = 408 || code = 425 || code = 429 || (code >= 500 && code <= 599) then
            ProviderHttpRetryAfter(retryDelay response, message)
        else
            ProviderHttpRefused message

    let private sendOnce
        maxResponseBytes
        (url: string)
        (authorization: RequestAuthorization)
        body
        (cancellation: Threading.CancellationToken)
        =
        let content = new ByteArrayContent(Utf8.encode body)
        content.Headers.ContentType <- Headers.MediaTypeHeaderValue("application/json", "utf-8")

        task {
            try
                use request = new HttpRequestMessage(HttpMethod.Post, url)
                request.Content <- content

                for name, value in authorization.headers do
                    if
                        String.IsNullOrWhiteSpace name
                        || value
                           |> Seq.exists (fun character -> character < '\u0020' || character > '\u007e')
                        || not (request.Headers.TryAddWithoutValidation(name, value))
                    then
                        invalidOp (sprintf "provider authorization produced an invalid HTTP header '%s'" name)

                let! response = http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation)

                if response.IsSuccessStatusCode then
                    return response
                else
                    use failedResponse = response

                    let! details = failureDetails maxResponseBytes failedResponse.Content cancellation

                    return raise (statusFailure failedResponse details)
            with :? TaskCanceledException when cancellation.IsCancellationRequested ->
                return raise (OperationCanceledException cancellation)
        }

    let readSse
        maxResponseBytes
        url
        (authorization: RequestAuthorization)
        body
        onData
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


            match response.Content.Headers.ContentType |> Option.ofObj with
            | Some contentType when contentType.MediaType = "application/json" ->
                let! body = HttpBody.readUtf8 maxResponseBytes response.Content cancellation
                onData body |> ignore
            | _ -> do! HttpBody.readSse maxResponseBytes response.Content onData cancellation
        }
