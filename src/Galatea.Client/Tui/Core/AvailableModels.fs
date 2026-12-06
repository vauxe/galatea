namespace Galatea.Tui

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
