namespace Galatea.App

[<RequireQualifiedAccess>]
type internal WorkspaceAccess =
    | Root of HostFileAuthority
    | WorkingDirectory

type internal HostFileAccess =
    { workspace: WorkspaceAccess
      excluded: string list
      notes: HostFileAuthority }

module internal HostFileAccess =
    /// The configured root, or the working directory without one.
    let authorityFor (access: HostFileAccess) workingDirectory =
        match access.workspace with
        | WorkspaceAccess.Root root -> Ok root
        | WorkspaceAccess.WorkingDirectory ->
            HostFileAuthority.tryCreate workingDirectory access.excluded
            |> Result.mapError _.Message
