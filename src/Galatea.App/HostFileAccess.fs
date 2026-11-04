namespace Galatea.App

[<RequireQualifiedAccess>]
type internal WorkspaceAccess =
    | Disabled
    | Root of HostFileAuthority
    | WorkingDirectory

type internal HostFileAccess =
    { workspace: WorkspaceAccess
      excluded: string list
      notes: HostFileAuthority }

module internal HostFileAccess =
    let authorityFor (access: HostFileAccess) workingDirectory =
        match access.workspace with
        | WorkspaceAccess.Disabled -> Ok None
        | WorkspaceAccess.Root root -> Ok(Some root)
        | WorkspaceAccess.WorkingDirectory ->
            HostFileAuthority.tryCreate workingDirectory access.excluded
            |> Result.map Some
            |> Result.mapError _.Message
