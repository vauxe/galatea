namespace Galatea.Runtime

open System
open System.IO

[<RequireQualifiedAccess>]
type internal DispatchError =
    | StaleRequest
    | BudgetInsufficient
    | Rejected of string

module internal DispatchError =
    let message =
        function
        | DispatchError.StaleRequest -> "Request context changed before dispatch."
        | DispatchError.BudgetInsufficient -> "Token budget cannot cover the next CallObservation."
        | DispatchError.Rejected detail -> detail

/// Internal transaction-abort signal: aborts the active SQLite transaction and returns `Error DispatchError` at the `Store` boundary.
type internal DispatchException(error) =
    inherit Exception(DispatchError.message error)
    member _.Error = error

/// Storage failure: callers must stop dispatch and preserve the original cause.
type StoreFailure(cause: exn) =
    inherit Exception("Store operation failed: " + cause.Message, cause)

/// A recoverable rejection: the transaction rolls back and the store stays usable.
module internal Dispatch =
    let reject detail =
        raise (DispatchException(DispatchError.Rejected detail))

    /// Reject the operation when caller-supplied input fails validation.
    let rejectOnError (result: Result<'value, string>) = Result.defaultWith reject result

    /// Raise a typed error from an earlier store operation again as a rejection of the enclosing operation.
    let propagate (result: Result<'value, DispatchError>) =
        match result with
        | Ok value -> value
        | Error error -> raise (DispatchException error)

/// Fatal store corruption or a broken invariant: callers must stop dispatch.
module internal Stored =
    let corrupt (reason: string) : 'value =
        raise (StoreFailure(InvalidDataException reason))

    /// Fail the store when stored data or already-validated material cannot be decoded or derived.
    let corruptOnError (result: Result<'value, string>) = Result.defaultWith corrupt result
