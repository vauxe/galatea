namespace Galatea.App.Providers

open System
open System.IO
open System.Net.Http
open System.Text.Json
open Galatea.Agent

/// Classification of provider and credential-service failures into the core's `ProviderError`. The provider
/// adapters and the ChatGPT credential modules share it.
module internal ProviderErrors =
    /// A classified failure raised by credential code. `code` keeps the native error code callers branch on.
    exception Failure of error: ProviderError * code: string option

    let private grantCodes =
        set
            [ "invalid_grant"
              "invalid_refresh_token"
              "token_expired"
              "refresh_token_expired"
              "refresh_token_invalidated"
              "refresh_token_reused" ]

    let private quotaCodes =
        set
            [ "subscription_sharing_usage_limit_exceeded"
              "credit_balance_exhausted"
              "organization_spend_limit_exceeded"
              "project_spend_limit_exceeded"
              "organization_usage_limit_exceeded"
              "insufficient_quota" ]

    let private permissionCodes =
        set
            [ "subscription_sharing_user_not_eligible"
              "subscription_sharing_route_not_supported"
              "chatpass_v2_scope_not_authorized"
              "chatpass_v2_invalid_authorization_context" ]

    let private unavailableKinds =
        set
            [ "overloaded_error"
              "api_error"
              "server_error"
              "timeout_error"
              "service_unavailable_error" ]

    let private unavailableCodes =
        set
            [ "server_error"
              "server_is_overloaded"
              "subscription_sharing_usage_unavailable"
              "subscription_sharing_user_unavailable"
              "temporarily_unavailable" ]

    let private anyOf (values: Set<string>) = Option.exists values.Contains

    /// Quota exhaustion is not retried: waiting does not restore credit.
    let classify (status: int option) (code: string option) (kind: string option) (message: string) =
        if
            code = Some "context_length_exceeded"
            || (kind = Some "invalid_request_error"
                && (message.Equals("prompt is too long", StringComparison.OrdinalIgnoreCase)
                    || message.StartsWith("prompt is too long:", StringComparison.OrdinalIgnoreCase)))
            || status = Some 413
            || kind = Some "request_too_large"
        then
            ProviderErrorKind.ContextLimit
        elif
            anyOf quotaCodes code
            || kind = Some "insufficient_quota"
            || kind = Some "billing_error"
        then
            ProviderErrorKind.Other
        elif
            status = Some 401
            || status = Some 403
            || kind = Some "authentication_error"
            || kind = Some "permission_error"
            || code = Some "subscription_sharing_invalid_user"
            || anyOf grantCodes code
            || anyOf permissionCodes code
        then
            ProviderErrorKind.Authentication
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
            ProviderErrorKind.Other

    let isInvalidGrant code = grantCodes.Contains code

    let private bounded limit (value: string) =
        if value.Length <= limit then
            value
        else
            let n =
                if Char.IsHighSurrogate value[limit - 1] then
                    limit - 1
                else
                    limit

            value.Substring(0, n) + "…"

    let describe status code kind requestId (retryAfter: TimeSpan option) (message: string) =
        [ requestId |> Option.map (fun id -> "request_id=" + bounded 100 id)
          status |> Option.map (fun value -> $"provider HTTP %d{value}:")
          code |> Option.map (fun value -> "code=" + bounded 128 value)
          kind |> Option.map (fun value -> "type=" + bounded 128 value)
          retryAfter
          |> Option.map (fun delay -> $"Suggested retry delay: %g{delay.TotalSeconds} seconds.")
          if code = Some "subscription_sharing_usage_limit_exceeded" then
              Some "Manage usage: https://chatgpt.com/settings/usage."
          else
              None
          Some(bounded 300 message) ]
        |> List.choose id
        |> String.concat " "

    let private create kind message started =
        { kind = kind
          message = message
          started = started
          retryAfter = None }

    /// A refusal decided locally, before any request was sent.
    let local message =
        Failure(create ProviderErrorKind.Authentication (bounded 300 message) false, None)

    let private requestIdOf (response: HttpResponseMessage) =
        [ "request-id"; "x-request-id" ]
        |> List.tryPick (fun name ->
            match response.Headers.TryGetValues name with
            | true, values -> nonNull values |> Seq.tryFind (String.IsNullOrWhiteSpace >> not)
            | _ -> None)

    let private retryAfterOf (response: HttpResponseMessage) =
        match response.Headers.RetryAfter |> Option.ofObj with
        | Some value when value.Delta.HasValue -> Some(max TimeSpan.Zero value.Delta.Value)
        | Some value when value.Date.HasValue -> Some(max TimeSpan.Zero (value.Date.Value - DateTimeOffset.UtcNow))
        | _ -> None

    /// The error object of an error body: `error`, `response.error`, or a root whose `type` is `error`.
    let private errorFields (details: string) =
        let text (element: JsonElement) (name: string) =
            match element.TryGetProperty name with
            | true, value when value.ValueKind = JsonValueKind.String -> value.GetString() |> Option.ofObj
            | _ -> None

        let objectField (element: JsonElement) (name: string) =
            match element.TryGetProperty name with
            | true, value when value.ValueKind = JsonValueKind.Object -> Some value
            | _ -> None

        try
            use document = JsonDocument.Parse details
            let root = document.RootElement

            if root.ValueKind <> JsonValueKind.Object then
                None
            else
                objectField root "error"
                |> Option.orElseWith (fun () ->
                    objectField root "response" |> Option.bind (fun r -> objectField r "error"))
                |> Option.orElseWith (fun () -> if text root "type" = Some "error" then Some root else None)
                |> Option.map (fun error -> text error "code", text error "type", text error "message")
        with :? JsonException ->
            None

    /// The failure for an unsuccessful credential-service response and its bounded body. Client errors other
    /// than a timeout mean the request was refused before any effect.
    let statusFailure (response: HttpResponseMessage) (details: string) =
        let status = int response.StatusCode
        let requestId = requestIdOf response
        let retryAfter = retryAfterOf response

        let code, kind, message =
            errorFields details |> Option.defaultValue (None, None, None)

        let detail = message |> Option.defaultValue details

        Failure(
            { kind = classify (Some status) code kind detail
              message = describe (Some status) code kind requestId retryAfter detail
              started = not (status >= 400 && status < 500 && status <> 408)
              retryAfter = retryAfter },
            code
        )

    /// An OAuth refusal: only the safe string code is kept, because descriptions may echo secrets.
    let oauthError (response: HttpResponseMessage) (code: string) =
        match statusFailure response (JsonSerializer.Serialize {| error = {| code = code |} |}) with
        | Failure(error, code) -> error, code
        | other -> raise other

    /// The same failure, known not to have reached the service.
    let notStarted (error: exn) =
        match error with
        | Failure(error, code) -> Failure({ error with started = false }, code)
        | :? HttpRequestException
        | :? IOException
        | :? TimeoutException
        | :? OperationCanceledException ->
            Failure(create ProviderErrorKind.Unavailable (bounded 300 error.Message) false, None)
        | other -> other

    let describeException (error: exn) =
        match error with
        | Failure(error, _) -> error.message
        | _ -> error.Message
