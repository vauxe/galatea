namespace Galatea.App.Providers

open System
open System.Net.Http
open System.Text.Json
open Galatea.Agent
open Galatea.App.Common

/// A failed request before the core learns whether output started.
type internal Fault =
    {
        kind: ProviderErrorKind
        message: string
        retryAfter: TimeSpan option
        requestId: string option
        submitted: bool
    }

module internal Fault =
    let bounded limit (value: string) =
        if value.Length <= limit then
            value
        else
            let n =
                if Char.IsHighSurrogate value[limit - 1] then
                    limit - 1
                else
                    limit

            value.Substring(0, n) + "…"

    let create kind message =
        {
            kind = kind
            message = message
            retryAfter = None
            requestId = None
            submitted = false
        }

    let malformed detail =
        create ProviderErrorKind.Other ("Invalid provider response: " + detail)

    let toProviderError generated (failure: Fault) : ProviderError =
        {
            kind = failure.kind
            message =
                [
                    match failure.requestId with
                    | Some id -> yield "request_id=" + bounded 100 id
                    | None -> ()
                    yield failure.message
                    match failure.retryAfter with
                    | Some delay -> yield $"Suggested retry delay: %g{delay.TotalSeconds} seconds."
                    | None -> ()
                ]
                |> String.concat " "
            started =
                (generated || failure.submitted)
                && failure.kind <> ProviderErrorKind.ContextLimit
            retryAfter = failure.retryAfter
        }

/// Classification of provider and credential-service failures into the core's `ProviderError`. The provider
/// adapters and the ChatGPT credential modules share it.
module internal ProviderErrors =
    /// A classified failure raised by credential code. `code` keeps the native error code callers branch on.
    exception Failure of error: ProviderError * code: string option

    let private grantCodes =
        set
            [
                "invalid_grant"
                "invalid_refresh_token"
                "token_expired"
                "refresh_token_expired"
                "refresh_token_invalidated"
                "refresh_token_reused"
            ]

    let private quotaCodes =
        set
            [
                "subscription_sharing_usage_limit_exceeded"
                "credit_balance_exhausted"
                "enforced_spend_limit_reached"
                "organization_spend_limit_exceeded"
                "project_spend_limit_exceeded"
                "organization_usage_limit_exceeded"
                "insufficient_quota"
            ]

    let private permissionCodes =
        set
            [
                "subscription_sharing_user_not_eligible"
                "subscription_sharing_route_not_supported"
                "chatpass_v2_scope_not_authorized"
                "chatpass_v2_invalid_authorization_context"
            ]

    let private unavailableKinds =
        set
            [
                "overloaded_error"
                "api_error"
                "server_error"
                "timeout_error"
                "service_unavailable_error"
            ]

    let private unavailableCodes =
        set
            [
                "server_error"
                "server_is_overloaded"
                "subscription_sharing_usage_unavailable"
                "subscription_sharing_user_unavailable"
                "temporarily_unavailable"
            ]

    let private anyOf (values: Set<string>) = Option.exists values.Contains

    let private outputLimitParameters =
        set [ "max_tokens"; "max_output_tokens"; "max_completion_tokens" ]

    let private contextLimitMessage (message: string) =
        let contains (phrase: string) =
            message.Contains(phrase, StringComparison.OrdinalIgnoreCase)

        let context =
            [
                "prompt is too long"
                "maximum context length"
                "context length exceeded"
                "input is too long"
            ]
            |> List.exists contains
            || (contains "context window"
                && (contains "exceed"
                    || contains "too long"
                    || contains "limit reached"
                    || contains "maximum"))

        let totalTokens =
            [
                "exceeds the maximum number of tokens"
                "token count exceeds"
                "too many tokens"
            ]
            |> List.exists contains

        (context || totalTokens)
        && not (outputLimitParameters |> Set.exists contains)
        && not (contains "allowed for output" || contains "output tokens")

    /// Quota exhaustion is not retried: waiting does not restore credit.
    let private classify status code kind parameter message =
        let outputLimit = anyOf outputLimitParameters parameter

        if
            not outputLimit
            && (code = Some "context_length_exceeded"
                || status = Some 413
                || kind = Some "request_too_large")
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
            not outputLimit
            && (status = Some 400 || kind = Some "invalid_request_error")
            && contextLimitMessage message
        then
            ProviderErrorKind.ContextLimit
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

    let private usageLimit = "subscription_sharing_usage_limit_exceeded"

    let private refusal status code kind parameter requestId retryAfter detail : Fault =
        { Fault.create
              (classify status code kind parameter detail)
              ([
                  match status with
                  | Some value -> yield $"provider HTTP %d{value}:"
                  | None -> ()
                  match code with
                  | Some value -> yield "code=" + Fault.bounded 128 value
                  | None -> ()
                  match kind with
                  | Some value -> yield "type=" + Fault.bounded 128 value
                  | None -> ()
                  match parameter with
                  | Some value -> yield "param=" + Fault.bounded 128 value
                  | None -> ()
                  if code = Some usageLimit then
                      yield "Manage usage: https://chatgpt.com/settings/usage."
                  yield Fault.bounded 300 detail
               ]
               |> String.concat " ") with
            requestId = requestId
            retryAfter =
                if code = Some usageLimit || code = Some "enforced_spend_limit_reached" then
                    None
                else
                    retryAfter
        }

    /// A refusal decided locally, before any request was sent.
    let localError message =
        Fault.create ProviderErrorKind.Authentication (Fault.bounded 300 message)
        |> Fault.toProviderError false

    let local message = Failure(localError message, None)

    let private nonBlank value =
        value |> Option.filter (String.IsNullOrWhiteSpace >> not)

    let private headerValue (headers: Headers.HttpResponseHeaders) name =
        match headers.TryGetValues name with
        | true, values -> nonNull values |> Seq.tryFind (String.IsNullOrWhiteSpace >> not)
        | _ -> None

    let private requestId kind headers =
        let primary, secondary =
            if kind = ProviderKind.Anthropic then
                "request-id", "x-request-id"
            else
                "x-request-id", "request-id"

        headerValue headers primary
        |> Option.orElseWith (fun () -> headerValue headers secondary)

    /// The delay a response suggests: `retry-after-ms`, then `Retry-After` seconds or date.
    let retryAfter
        (now: DateTimeOffset)
        (milliseconds: string option)
        (header: Headers.RetryConditionHeaderValue option)
        =
        milliseconds
        |> Option.bind (fun value ->
            match
                Double.TryParse(value, Globalization.NumberStyles.Float, Globalization.CultureInfo.InvariantCulture)
            with
            | true, ms when ms >= 0. && ms < TimeSpan.MaxValue.TotalMilliseconds -> Some(TimeSpan.FromMilliseconds ms)
            | _ -> None)
        |> Option.orElseWith (fun () ->
            header
            |> Option.bind (fun value ->
                if value.Delta.HasValue then
                    Some(max TimeSpan.Zero value.Delta.Value)
                elif value.Date.HasValue then
                    Some(max TimeSpan.Zero (value.Date.Value - now))
                else
                    None))

    let private responseDelay (headers: Headers.HttpResponseHeaders) =
        retryAfter DateTimeOffset.UtcNow (headerValue headers "retry-after-ms") (Option.ofObj headers.RetryAfter)

    let withStreamHeaders kind headers (failure: Fault) =
        { failure with
            requestId = failure.requestId |> Option.orElseWith (fun () -> requestId kind headers)
            retryAfter =
                match failure.kind with
                | ProviderErrorKind.RateLimit
                | ProviderErrorKind.Unavailable ->
                    failure.retryAfter |> Option.orElseWith (fun () -> responseDelay headers)
                | _ -> failure.retryAfter
        }

    let private text name root =
        ProviderJson.peekText name root |> nonBlank

    let private responseStatus (field: string -> JsonElement option) =
        let numeric name =
            field name
            |> Option.bind (fun value ->
                match value.ValueKind with
                | JsonValueKind.Number ->
                    match value.TryGetInt32() with
                    | true, status when status >= 100 && status <= 599 -> Some status
                    | _ -> None
                | _ -> None)

        numeric "status" |> Option.orElseWith (fun () -> numeric "status_code")

    let private errorObject (field: string -> JsonElement option) =
        let objectField name value =
            ProviderJson.field name value
            |> Option.filter (fun found -> found.ValueKind = JsonValueKind.Object)

        field "error"
        |> Option.filter (fun value -> value.ValueKind = JsonValueKind.Object)
        |> Option.orElseWith (fun () -> field "response" |> Option.bind (objectField "error"))


    let private errorFields field =
        match errorObject field with
        | Some error -> Some(fun name -> ProviderJson.field name error)
        | None when field "type" |> Option.bind StrictJson.text |> nonBlank = Some "error" -> Some field
        | None -> None

    let private readCode fields =
        fields "code"
        |> Option.bind StrictJson.text
        |> nonBlank
        |> Option.orElseWith (fun () -> fields "details" |> Option.bind (text "error_code"))

    let private bodyRequestId field error =
        field "request_id"
        |> Option.bind StrictJson.text
        |> nonBlank
        |> Option.orElseWith (fun () -> field "response" |> Option.bind (text "request_id"))
        |> Option.orElseWith (fun () ->
            error
            |> Option.bind (fun fields -> fields "request_id" |> Option.bind StrictJson.text |> nonBlank))

    let private fromBody (status: int option) headerId delay fallback field error =
        let read name =
            error
            |> Option.bind (fun fields -> fields name |> Option.bind StrictJson.text |> nonBlank)

        let code, kind, detail = Option.bind readCode error, read "type", read "message"

        let requestId = headerId |> Option.orElseWith (fun () -> bodyRequestId field error)

        let failure =
            if
                status.IsNone
                && code.IsNone
                && detail.IsNone
                && (kind.IsNone || kind = Some "error")
            then
                { Fault.malformed "Provider error has no type, code, or message." with
                    requestId = requestId
                }
            else
                refusal status code kind (read "param") requestId delay (Option.defaultValue fallback detail)

        failure, code

    let checkFields field =
        match errorFields field with
        | Some error ->
            let failure, _ =
                fromBody (responseStatus field) None None "Provider returned an error." field (Some error)

            Error failure
        | None -> Ok()

    let check root =
        checkFields (fun name -> ProviderJson.field name root)

    let statusFailure kind (response: HttpResponseMessage) details =
        let status = Some(int response.StatusCode)
        let requestId = requestId kind response.Headers
        let delay = responseDelay response.Headers

        match StrictJson.parseObject "Provider error" details with
        | Ok root ->
            fromBody
                status
                requestId
                delay
                details
                (fun name -> ProviderJson.field name root)
                (errorFields (fun name -> ProviderJson.field name root))
        | Error _ -> refusal status None None None requestId delay details, None

    /// An unsuccessful credential-service response and its bounded body.
    let credentialFailure (response: HttpResponseMessage) details =
        let failure, code = statusFailure ProviderKind.ChatGpt response details
        let status = int response.StatusCode
        let uncertain = status < 400 || status >= 500 || status = 408
        Fault.toProviderError uncertain failure, code

    /// An OAuth refusal: only the safe string code is kept, because descriptions may echo secrets.
    let oauthError (response: HttpResponseMessage) (code: string) =
        let fault =
            refusal
                (Some(int response.StatusCode))
                (Some code)
                None
                None
                (requestId ProviderKind.ChatGpt response.Headers)
                (responseDelay response.Headers)
                "ChatGPT authentication request was rejected."

        Fault.toProviderError false fault, Some code

    let notSentError (failure: exn) =
        Fault.create ProviderErrorKind.Unavailable (Fault.bounded 300 failure.Message)
        |> Fault.toProviderError false

    let describeException (error: exn) =
        match error with
        | Failure(error, _) -> error.message
        | _ -> error.Message
