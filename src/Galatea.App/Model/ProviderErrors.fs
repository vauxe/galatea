namespace Galatea.App

open System
open System.IO
open System.Net.Http
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

/// Protocol decoders preserve native facts; Runtime owns recovery and accounting.
module internal ProviderErrors =
    exception Failure of ProviderError * ExecutionEvidence * string

    let private bounded error =
        let field limit =
            Option.map (UnicodeText.prefixScalars limit)

        { error with
            code = field 128 error.code
            errorType = field 128 error.errorType
            parameter = field 128 error.parameter
            requestId = field 100 error.requestId }

    let private failure error execution detail =
        Failure(bounded error, execution, UnicodeText.prefixScalars 300 detail)

    let local kind detail =
        failure (ProviderError.create kind) ExecutionEvidence.NotStarted detail

    let responseStatus root =
        ProviderJson.count root "status"
        |> Option.orElseWith (fun () -> ProviderJson.count root "status_code")
        |> Option.filter (fun value -> value >= 100L && value <= 599L)
        |> Option.map int

    let private requestId root =
        JsonValue.field root "request_id"
        |> Option.filter (fun value -> value.ValueKind = JsonValueKind.String)
        |> Option.map (fun value -> value.GetString() |> nonNull)
        |> Option.filter (String.IsNullOrWhiteSpace >> not)

    let private errorObject (root: JsonElement) =
        let field name (value: JsonElement) =
            if value.ValueKind = JsonValueKind.Object then
                match value.TryGetProperty(name: string) with
                | true, found when found.ValueKind = JsonValueKind.Object -> Some found
                | _ -> None
            else
                None

        field "error" root
        |> Option.orElseWith (fun () -> field "response" root |> Option.bind (field "error"))
        |> Option.orElseWith (fun () ->
            if JsonValue.optionalString root "type" = Some "error" then
                Some root
            else
                None)

    let private classify status code kind (message: string) =
        let has values value =
            value |> Option.exists (fun value -> List.contains value values)

        if
            code = Some "context_length_exceeded"
            || (kind = Some "invalid_request_error"
                && (message.Equals("prompt is too long", StringComparison.OrdinalIgnoreCase)
                    || message.StartsWith("prompt is too long:", StringComparison.OrdinalIgnoreCase)))
        then
            ProviderErrorKind.ContextLimit
        elif status = Some 413 || kind = Some "request_too_large" then
            ProviderErrorKind.RequestTooLarge
        elif
            has
                [ "subscription_sharing_usage_limit_exceeded"
                  "credit_balance_exhausted"
                  "organization_spend_limit_exceeded"
                  "project_spend_limit_exceeded"
                  "organization_usage_limit_exceeded"
                  "insufficient_quota" ]
                code
            || has [ "insufficient_quota"; "billing_error" ] kind
        then
            ProviderErrorKind.Quota
        elif
            status = Some 401
            || kind = Some "authentication_error"
            || has
                [ "subscription_sharing_invalid_user"
                  "invalid_grant"
                  "invalid_refresh_token"
                  "token_expired"
                  "refresh_token_expired"
                  "refresh_token_invalidated"
                  "refresh_token_reused" ]
                code
        then
            ProviderErrorKind.Authentication
        elif
            status = Some 403
            || kind = Some "permission_error"
            || has
                [ "subscription_sharing_user_not_eligible"
                  "subscription_sharing_route_not_supported"
                  "chatpass_v2_scope_not_authorized"
                  "chatpass_v2_invalid_authorization_context" ]
                code
        then
            ProviderErrorKind.Permission
        elif
            has
                [ "subscription_sharing_unsupported_capability"
                  "invalid_client"
                  "invalid_scope" ]
                code
        then
            ProviderErrorKind.InvalidRequest
        elif
            status = Some 429
            || kind = Some "rate_limit_error"
            || has [ "rate_limit_exceeded"; "slow_down" ] code
        then
            ProviderErrorKind.RateLimit
        elif
            (status
             |> Option.exists (fun value -> value = 408 || value = 425 || value >= 500))
            || has
                [ "overloaded_error"
                  "api_error"
                  "server_error"
                  "timeout_error"
                  "service_unavailable_error" ]
                kind
            || has
                [ "server_error"
                  "server_is_overloaded"
                  "subscription_sharing_usage_unavailable"
                  "subscription_sharing_user_unavailable"
                  "temporarily_unavailable" ]
                code
        then
            ProviderErrorKind.Unavailable
        elif
            (status |> Option.exists (fun value -> value >= 400 && value < 500))
            || has [ "invalid_request_error"; "not_found_error"; "conflict_error" ] kind
        then
            ProviderErrorKind.InvalidRequest
        else
            ProviderErrorKind.Unknown

    let private decode status root =
        errorObject root
        |> Option.map (fun value ->
            let code = JsonValue.optionalString value "code"
            let kind = JsonValue.optionalString value "type"
            let message = JsonValue.optionalString value "message"

            if
                code |> Option.forall String.IsNullOrWhiteSpace
                && (kind
                    |> Option.forall (fun value -> String.IsNullOrWhiteSpace value || value = "error"))
                && (message |> Option.forall String.IsNullOrWhiteSpace)
            then
                raise (JsonValue.InvalidJson "Provider error has no type, code, or message.")

            let detail = message |> Option.defaultValue "Provider returned an error."

            { ProviderError.create (classify status code kind detail) with
                status = status
                code = code
                errorType = kind
                parameter = JsonValue.optionalString value "param"
                requestId = requestId root },
            detail)

    let checkResponseError root =
        decode (responseStatus root) root
        |> Option.iter (fun (error, detail) ->
            let execution =
                if error.kind = ProviderErrorKind.ContextLimit then
                    ExecutionEvidence.NotStarted
                else
                    ExecutionEvidence.Unknown

            raise (failure error execution detail))

    let private headerRequestId (response: HttpResponseMessage) =
        [ "request-id"; "x-request-id" ]
        |> List.tryPick (fun name ->
            match response.Headers.TryGetValues name with
            | true, values -> nonNull values |> Seq.tryFind (String.IsNullOrWhiteSpace >> not)
            | _ -> None)

    let private retryAfter (response: HttpResponseMessage) =
        match response.Headers.RetryAfter |> Option.ofObj with
        | Some retry when retry.Delta.HasValue -> Some(max TimeSpan.Zero retry.Delta.Value)
        | Some retry when retry.Date.HasValue -> Some(max TimeSpan.Zero (retry.Date.Value - DateTimeOffset.UtcNow))
        | _ -> None

    let private headers preferHeader (response: HttpResponseMessage) error =
        let identity = headerRequestId response

        { error with
            requestId =
                if preferHeader then
                    identity |> Option.orElse error.requestId
                else
                    error.requestId |> Option.orElse identity
            retryAfter = error.retryAfter |> Option.orElseWith (fun () -> retryAfter response) }

    let statusFailure (response: HttpResponseMessage) details =
        let status = int response.StatusCode

        let fallback () =
            { ProviderError.create (classify (Some status) None None "") with
                status = Some status },
            details

        let error, detail =
            try
                use document = JsonDocument.Parse(details: string)

                let error, detail =
                    decode (Some status) document.RootElement |> Option.defaultWith fallback

                { error with
                    requestId = error.requestId |> Option.orElseWith (fun () -> requestId document.RootElement) },
                detail
            with
            | :? JsonException
            | JsonValue.InvalidJson _ -> fallback ()

        let execution =
            if status >= 400 && status < 500 && status <> 408 then
                ExecutionEvidence.NotStarted
            else
                ExecutionEvidence.Unknown

        failure (headers true response error) execution detail

    // OAuth exposes a string code and may echo secrets in descriptions. Normalize only the safe code.
    let oauthError response code =
        let body = JsonSerializer.Serialize {| error = {| code = code |} |}

        match statusFailure response body with
        | Failure(error, _, _) -> error
        | _ -> invalidOp "OAuth classification did not return a provider error."

    let private normalize (error: exn) =
        let unknown kind detail =
            Some(ProviderError.create kind, ExecutionEvidence.Unknown, detail)

        match error with
        | Failure(error, execution, detail) -> Some(error, execution, detail)
        | JsonValue.InvalidJson detail -> unknown ProviderErrorKind.InvalidResponse detail
        | :? JsonException
        | :? InvalidDataException -> unknown ProviderErrorKind.InvalidResponse error.Message
        | :? HttpRequestException
        | :? Net.WebSockets.WebSocketException
        | :? IOException
        | :? TimeoutException
        | :? OperationCanceledException -> unknown ProviderErrorKind.Transport error.Message
        | _ -> None

    let notStarted error =
        match normalize error with
        | Some(error, _, detail) -> failure error ExecutionEvidence.NotStarted detail
        | None -> error

    let enrich (response: HttpResponseMessage) error =
        match normalize error with
        | Some(error, execution, detail) -> failure (headers false response error) execution detail
        | None -> error

    /// Inspect evidence without validating unrelated fields or masking usage and protocol errors.
    let rec generated (value: JsonElement) =
        if value.ValueKind <> JsonValueKind.Object then
            false
        else
            let kind =
                JsonValue.field value "type"
                |> Option.filter (fun field -> field.ValueKind = JsonValueKind.String)
                |> Option.map (fun field -> field.GetString() |> nonNull)
                |> Option.defaultValue ""

            kind.StartsWith("response.output", StringComparison.Ordinal)
            || kind.StartsWith("response.reasoning", StringComparison.Ordinal)
            || kind.StartsWith("response.refusal", StringComparison.Ordinal)
            || kind.StartsWith("response.function_call", StringComparison.Ordinal)
            || kind = "content_block_start"
            || kind = "content_block_delta"
            || (JsonValue.field value "response" |> Option.exists generated)
            || ([ "output"; "content"; "choices" ]
                |> List.exists (fun name ->
                    JsonValue.field value name
                    |> Option.exists (fun field -> field.ValueKind = JsonValueKind.Array && field.GetArrayLength() > 0)))

    let private describe (error: ProviderError) message =
        String.concat
            " "
            [ yield!
                  error.requestId
                  |> Option.map (fun value -> "request_id=" + value)
                  |> Option.toList
              yield!
                  error.status
                  |> Option.map (fun value -> sprintf "provider HTTP %d:" value)
                  |> Option.toList
              yield! error.code |> Option.map (fun value -> "code=" + value) |> Option.toList
              yield! error.errorType |> Option.map (fun value -> "type=" + value) |> Option.toList
              yield! error.parameter |> Option.map (fun value -> "param=" + value) |> Option.toList
              if
                  error.kind = ProviderErrorKind.RateLimit
                  || error.kind = ProviderErrorKind.Unavailable
              then
                  match error.retryAfter with
                  | Some delay -> yield $"Suggested retry delay: %g{delay.TotalSeconds} seconds."
                  | None -> ()
              if error.code = Some "subscription_sharing_usage_limit_exceeded" then
                  yield "Manage usage: https://chatgpt.com/settings/usage."
              yield UnicodeText.prefixScalars 300 message ]

    let describeException (error: exn) =
        match error with
        | Failure(provider, _, detail) -> describe (bounded provider) detail
        | _ -> error.Message

    let captureOutcome
        (limits: ContentLimits)
        (cancellation: CancellationToken)
        evidence
        (call: unit -> Task<TurnResponse>)
        =
        let failed error execution detail =
            let execution =
                match evidence (), execution with
                | ExecutionEvidence.Started, _
                | _, ExecutionEvidence.Started -> ExecutionEvidence.Started
                | ExecutionEvidence.NotStarted, _ -> ExecutionEvidence.NotStarted
                | _, value -> value

            let error = bounded error

            let problem =
                Problem.provider
                    error
                    execution
                    (ProviderJson.content limits (UnicodeText.prefixScalars 1024 (describe error detail)))

            match error.kind with
            | ProviderErrorKind.Transport -> CallOutcome.Indeterminate problem
            | ProviderErrorKind.InvalidResponse -> CallOutcome.Failed problem
            | _ when execution = ExecutionEvidence.Started -> CallOutcome.Failed problem
            | _ -> CallOutcome.Refused problem

        task {
            try
                let! result = call ()
                return CallOutcome.Returned result
            with
            | :? OperationCanceledException when cancellation.IsCancellationRequested ->
                return raise (OperationCanceledException cancellation)
            | error ->
                match normalize error with
                | Some(error, execution, detail) -> return failed error execution detail
                | None -> return raise error
        }
