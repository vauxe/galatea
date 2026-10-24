namespace Galatea.Runtime

open System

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

type internal DispatchException(error) =
    inherit Exception(DispatchError.message error)
    member _.Error = error

module internal Dispatch =
    let reject detail =
        raise (DispatchException(DispatchError.Rejected detail))

    let require =
        function
        | Ok value -> value
        | Error error -> reject (sprintf "%A" error)
