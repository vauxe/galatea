namespace Galatea.App.Providers

open System.Threading
open Galatea.Agent
open Galatea.App

/// Bridge from the shared ChatGPT credential source, which still reports failures with the previous
/// Runtime error record, to `ProviderError`. It is the only Providers file that names that record;
/// replace it when the ChatGPT credential modules adopt `ProviderError` directly.
module internal LegacyAuth =
    let private kind (legacy: ProviderFaultKind) =
        match legacy with
        | ProviderFaultKind.Authentication
        | ProviderFaultKind.Permission -> ProviderErrorKind.Authentication
        | ProviderFaultKind.RateLimit -> ProviderErrorKind.RateLimit
        | ProviderFaultKind.Unavailable
        | ProviderFaultKind.Transport -> ProviderErrorKind.Unavailable
        | ProviderFaultKind.ContextLimit
        | ProviderFaultKind.RequestTooLarge -> ProviderErrorKind.ContextLimit
        | ProviderFaultKind.InvalidRequest -> ProviderErrorKind.InvalidRequest
        | ProviderFaultKind.Quota
        | ProviderFaultKind.InvalidResponse
        | ProviderFaultKind.Unknown -> ProviderErrorKind.Other

    /// Authorization headers, or the refusal the credential source reported before any model request was sent.
    let authorize (source: ChatGptAuth.Source) (cancellation: CancellationToken) =
        task {
            try
                let! headers = source.authorize cancellation
                return Ok headers
            with ProviderErrors.Failure(error, _, _) as failure ->
                return
                    Error
                        { kind = kind error.kind
                          message = ProviderErrors.describeException failure
                          started = false
                          retryAfter = error.retryAfter }
        }
