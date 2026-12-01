namespace Galatea.Tui

open Galatea.Protocol

[<RequireQualifiedAccess>]
type AvailableModelState =
    | Loading of requestId: string
    | Ready of AvailableModel list
    | Failed of string

module internal AvailableModels =
    let pending =
        function
        | Some(_, AvailableModelState.Loading id) -> Some id
        | _ -> None

    let needsLoad hasPending target current =
        target <> Option.map fst current
        || (pending current |> Option.exists (hasPending >> not))

    let beginLoad id provider =
        Some(provider, AvailableModelState.Loading id), Request.Settings(id, SettingsRequest.AvailableModels provider)

    let accepts id provider =
        (=) (Some(provider, AvailableModelState.Loading id))
