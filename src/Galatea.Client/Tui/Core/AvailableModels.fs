namespace Galatea.Tui

open Galatea.App.Common
open Galatea.Protocol

[<RequireQualifiedAccess>]
type AvailableModelState =
    | Loading of requestId: string * previous: AvailableModel list option
    | Ready of AvailableModel list
    | Failed of reason: string * previous: AvailableModel list option

    member this.models =
        match this with
        | Ready models -> Some models
        | Loading(_, previous)
        | Failed(_, previous) -> previous

type AvailableModelEntry =
    {
        definition: ProviderDto option
        state: AvailableModelState
    }

module internal AvailableModels =
    let finish previous =
        function
        | Ok models -> AvailableModelState.Ready models
        | Error reason -> AvailableModelState.Failed(reason, previous)

    let reconcileEffort support sameModel current =
        match support with
        | ReasoningSupport.Supported(levels, preferred) ->
            current
            |> Option.filter (fun value -> List.contains value levels)
            |> Option.defaultValue preferred
            |> Some
        | ReasoningSupport.Unknown when sameModel -> current
        | _ -> None
