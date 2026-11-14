namespace Galatea.App

open System
open System.IO
open System.Net.Http
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea.Core
open Galatea.Json
open Galatea.Runtime

/// Protocol decoders preserve native facts; Runtime owns recovery and accounting.
module internal ProviderErrors =
    exception Failure of ProviderError * ExecutionEvidence * string

    let private bounded error =
        let cap limit =
            Option.map (UnicodeText.prefixScalars limit)

        { error with
            code = cap 128 error.code
            errorType = cap 128 error.errorType
            parameter = cap 128 error.parameter
            requestId = cap 100 error.requestId }

    let private failure error execution detail =
        Failure(bounded error, execution, UnicodeText.prefixScalars 300 detail)

    let local kind detail =
        failure (ProviderError.create kind) ExecutionEvidence.NotStarted detail

    let responseStatus root =
        ProviderJson.count root "status"
        |> Option.orElseWith (fun () -> ProviderJson.count root "status_code")
        |> Option.filter (fun v -> v >= 100L && v <= 599L)
        |> Option.map int

    let private requestId (root: JsonElement) =
        if root.ValueKind = JsonValueKind.Object then
            ProviderJson.field root "request_id"
            |> Option.bind StrictJson.text
            |> Option.filter (String.IsNullOrWhiteSpace >> not)
        else
            None

    let private errorObject (root: JsonElement) =
        if root.ValueKind <> JsonValueKind.Object then
            None
        else
            let sub name (value: JsonElement) =
                match value.TryGetProperty(name: string) with
                | true, found when found.ValueKind = JsonValueKind.Object -> Some found
                | _ -> None

            sub "error" root
            |> Option.orElseWith (fun () -> sub "response" root |> Option.bind (sub "error"))
            |> Option.orElseWith (fun () ->
                if ProviderJson.optionalString root "type" = Some "error" then
                    Some root
                else
                    None)

    let private grantCodes =
        [| "invalid_grant"
           "invalid_refresh_token"
           "token_expired"
           "refresh_token_expired"
           "refresh_token_invalidated"
           "refresh_token_reused" |]

    let isInvalidGrant code = Array.contains code grantCodes

    let private quotaCodes =
        [| "subscription_sharing_usage_limit_exceeded"
           "credit_balance_exhausted"
           "organization_spend_limit_exceeded"
           "project_spend_limit_exceeded"
           "organization_usage_limit_exceeded"
           "insufficient_quota" |]

    let private permissionCodes =
        [| "subscription_sharing_user_not_eligible"
           "subscription_sharing_route_not_supported"
           "chatpass_v2_scope_not_authorized"
           "chatpass_v2_invalid_authorization_context" |]

    let private unavailableKinds =
        [| "overloaded_error"
           "api_error"
           "server_error"
           "timeout_error"
           "service_unavailable_error" |]

    let private unavailableCodes =
        [| "server_error"
           "server_is_overloaded"
           "subscription_sharing_usage_unavailable"
           "subscription_sharing_user_unavailable"
           "temporarily_unavailable" |]

    let private anyOf values =
        Option.exists (fun v -> Array.contains v values)

    let private classify status code kind (message: string) =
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
            anyOf quotaCodes code
            || kind = Some "insufficient_quota"
            || kind = Some "billing_error"
        then
            ProviderErrorKind.Quota
        elif
            status = Some 401
            || kind = Some "authentication_error"
            || code = Some "subscription_sharing_invalid_user"
            || anyOf grantCodes code
        then
            ProviderErrorKind.Authentication
        elif
            status = Some 403
            || kind = Some "permission_error"
            || anyOf permissionCodes code
        then
            ProviderErrorKind.Permission
        elif
            code = Some "subscription_sharing_unsupported_capability"
            || code = Some "invalid_client"
            || code = Some "invalid_scope"
        then
            ProviderErrorKind.InvalidRequest
        elif
            status = Some 429
            || kind = Some "rate_limit_error"
            || code = Some "rate_limit_exceeded"
            || code = Some "slow_down"
        then
            ProviderErrorKind.RateLimit
        elif
            Option.exists (fun s -> s = 408 || s = 425 || s >= 500) status
            || anyOf unavailableKinds kind
            || anyOf unavailableCodes code
        then
            ProviderErrorKind.Unavailable
        elif
            Option.exists (fun s -> s >= 400 && s < 500) status
            || kind = Some "invalid_request_error"
            || kind = Some "not_found_error"
            || kind = Some "conflict_error"
        then
            ProviderErrorKind.InvalidRequest
        else
            ProviderErrorKind.Unknown

    let private decode status root =
        errorObject root
        |> Option.map (fun value ->
            let code = ProviderJson.optionalString value "code"
            let kind = ProviderJson.optionalString value "type"
            let message = ProviderJson.optionalString value "message"
            let blank = Option.forall String.IsNullOrWhiteSpace

            if
                blank code
                && blank message
                && Option.forall (fun k -> String.IsNullOrWhiteSpace k || k = "error") kind
            then
                raise (ProviderJson.InvalidJson "Provider error has no type, code, or message.")

            let detail = Option.defaultValue "Provider returned an error." message

            { ProviderError.create (classify status code kind detail) with
                status = status
                code = code
                errorType = kind
                parameter = ProviderJson.optionalString value "param"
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

    let private headers preferHeader (response: HttpResponseMessage) error =
        let identity =
            [ "request-id"; "x-request-id" ]
            |> List.tryPick (fun name ->
                match response.Headers.TryGetValues name with
                | true, values -> nonNull values |> Seq.tryFind (String.IsNullOrWhiteSpace >> not)
                | _ -> None)

        let retry =
            match response.Headers.RetryAfter |> Option.ofObj with
            | Some r when r.Delta.HasValue -> Some(max TimeSpan.Zero r.Delta.Value)
            | Some r when r.Date.HasValue -> Some(max TimeSpan.Zero (r.Date.Value - DateTimeOffset.UtcNow))
            | _ -> None

        { error with
            requestId =
                if preferHeader then
                    Option.orElse error.requestId identity
                else
                    Option.orElse identity error.requestId
            retryAfter = Option.orElse retry error.retryAfter }

    let statusFailure (response: HttpResponseMessage) details =
        let status = int response.StatusCode

        let fallback reqId =
            { ProviderError.create (classify (Some status) None None "") with
                status = Some status
                requestId = reqId },
            details

        let error, detail =
            try
                use document = JsonDocument.Parse(details: string)
                let root = document.RootElement

                decode (Some status) root
                |> Option.defaultWith (fun () -> fallback (requestId root))
            with
            | :? JsonException
            | ProviderJson.InvalidJson _ -> fallback None

        let execution =
            if status >= 400 && status < 500 && status <> 408 then
                ExecutionEvidence.NotStarted
            else
                ExecutionEvidence.Unknown

        failure (headers true response error) execution detail

    // OAuth exposes a string code and may echo secrets in descriptions. Normalize only the safe code.
    let oauthError response code =
        match statusFailure response (JsonSerializer.Serialize {| error = {| code = code |} |}) with
        | Failure(error, _, _) -> error
        | _ -> invalidOp "OAuth classification did not return a provider error."

    let private normalize (error: exn) =
        let unknown kind detail =
            Some(ProviderError.create kind, ExecutionEvidence.Unknown, detail)

        match error with
        | Failure(error, execution, detail) -> Some(error, execution, detail)
        | ProviderJson.InvalidJson detail -> unknown ProviderErrorKind.InvalidResponse detail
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
        value.ValueKind = JsonValueKind.Object
        && (let kind =
                ProviderJson.field value "type"
                |> Option.bind StrictJson.text
                |> Option.defaultValue ""

            kind.StartsWith("response.output", StringComparison.Ordinal)
            || kind.StartsWith("response.reasoning", StringComparison.Ordinal)
            || kind.StartsWith("response.refusal", StringComparison.Ordinal)
            || kind.StartsWith("response.function_call", StringComparison.Ordinal)
            || kind = "content_block_start"
            || kind = "content_block_delta"
            || Option.exists generated (ProviderJson.field value "response")
            || [ "output"; "content"; "choices" ]
               |> List.exists (fun name ->
                   ProviderJson.field value name
                   |> Option.exists (fun f -> f.ValueKind = JsonValueKind.Array && f.GetArrayLength() > 0)))

    let private describe (error: ProviderError) message =
        [ error.requestId |> Option.map ((+) "request_id=")
          error.status |> Option.map (sprintf "provider HTTP %d:")
          error.code |> Option.map ((+) "code=")
          error.errorType |> Option.map ((+) "type=")
          error.parameter |> Option.map ((+) "param=")
          match error.kind, error.retryAfter with
          | (ProviderErrorKind.RateLimit | ProviderErrorKind.Unavailable), Some delay ->
              Some $"Suggested retry delay: %g{delay.TotalSeconds} seconds."
          | _ -> None
          if error.code = Some "subscription_sharing_usage_limit_exceeded" then
              Some "Manage usage: https://chatgpt.com/settings/usage."
          else
              None
          Some(UnicodeText.prefixScalars 300 message) ]
        |> List.choose id
        |> String.concat " "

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
        task {
            try
                let! result = call ()
                return CallOutcome.Returned result
            with
            | :? OperationCanceledException when cancellation.IsCancellationRequested ->
                return raise (OperationCanceledException cancellation)
            // boundary: Provider invocation normalizes recognized HTTP/transport errors into CallOutcome and rethrows bugs.
            | error ->
                match normalize error with
                | None -> return raise error
                | Some(error, execution, detail) ->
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

                    return
                        match error.kind with
                        | ProviderErrorKind.Transport -> CallOutcome.Indeterminate problem
                        | ProviderErrorKind.InvalidResponse -> CallOutcome.Failed problem
                        | _ when execution = ExecutionEvidence.Started -> CallOutcome.Failed problem
                        | _ -> CallOutcome.Refused problem
        }
