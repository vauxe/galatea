namespace Galatea

open System
open System.IO

module internal HostPaths =
    let comparison =
        if OperatingSystem.IsMacOS() then
            StringComparison.OrdinalIgnoreCase
        else
            StringComparison.Ordinal

    let within comparison (directory: string) (path: string) =
        let directory = (Path.GetFullPath directory).TrimEnd(Path.DirectorySeparatorChar)
        let path = (Path.GetFullPath path).TrimEnd(Path.DirectorySeparatorChar)

        String.Equals(path, directory, comparison)
        || path.StartsWith(directory + Path.DirectorySeparatorChar.ToString(), comparison)

    let hasDatabase directory =
        if File.Exists(Path.Combine(directory, "galatea.sqlite")) then
            true
        elif
            [ "agent.sqlite"; "channels.sqlite" ]
            |> List.exists (fun name -> File.Exists(Path.Combine(directory, name)))
        then
            raise (
                InvalidDataException
                    "Incompatible legacy store. Back up or migrate the old data directory, or use a fresh data directory."
            )
        else
            false
