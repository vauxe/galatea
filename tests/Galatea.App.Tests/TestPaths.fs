module Galatea.App.TestPaths

open System
open System.IO

let absolutePath (path: string) = Path.GetFullPath(path, "/")

// Resolve existing ancestors before creating authority-scoped temporary workspaces.
let rec private physicalDirectory (directory: DirectoryInfo) =
    match directory.Parent with
    | null -> directory.FullName
    | parent ->
        let path = Path.Combine(physicalDirectory parent, directory.Name)

        match DirectoryInfo(path).ResolveLinkTarget true with
        | null -> path
        | target -> target.FullName

let temporaryPath prefix =
    // macOS's per-user temporary directory can exceed the Unix socket path limit.
    let root =
        if OperatingSystem.IsMacOS() then
            "/private/tmp"
        else
            Path.GetTempPath()

    Path.Combine(physicalDirectory (DirectoryInfo root), prefix + Guid.NewGuid().ToString("N"))
