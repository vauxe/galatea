module Galatea.App.TestPaths

open System
open System.IO

// Synthetic paths use the current drive on Windows and the filesystem root on Unix.
let absolutePath (path: string) =
    Path.GetFullPath(path, Path.GetPathRoot Environment.CurrentDirectory |> nonNull)

// Resolve existing ancestors before creating authority-scoped temporary workspaces.
let rec private physicalDirectory (directory: DirectoryInfo) =
    let path =
        match directory.Parent with
        | null -> directory.FullName
        | parent -> Path.Combine(physicalDirectory parent, directory.Name)

    match DirectoryInfo(path).ResolveLinkTarget true with
    | null -> path
    | target -> target.FullName

let temporaryPath prefix =
    Path.Combine(physicalDirectory (DirectoryInfo(Path.GetTempPath())), prefix + Guid.NewGuid().ToString("N"))
