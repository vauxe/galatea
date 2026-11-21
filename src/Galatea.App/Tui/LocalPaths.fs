namespace Galatea.Tui

open System
open System.IO

/// Local path completion for `@` references. The client and its host share the user's machine, so the client lists
/// the working directory itself; the agent later reads the referenced file with its own tools and permissions.
module internal LocalPaths =
    /// Directories that rarely hold files a user wants to reference.
    let private skipped =
        set [ ".git"; "node_modules"; "bin"; "obj"; "artifacts"; ".galatea" ]

    let private maximumVisited = 5_000
    let private maximumResults = 50

    /// Relative paths under `directory` that contain `query` (case-insensitive), breadth-first and bounded.
    /// An unreadable directory contributes nothing.
    let find (directory: string) (query: string) =
        let results = ResizeArray<string>()
        let pending = Collections.Generic.Queue<string>()
        let mutable visited = 0
        pending.Enqueue directory

        let relative (path: string) =
            Path.GetRelativePath(directory, path).Replace('\\', '/')

        while pending.Count > 0 && visited < maximumVisited && results.Count < maximumResults do
            let current = pending.Dequeue()

            let entries =
                try
                    Directory.EnumerateFileSystemEntries current |> Seq.sort |> Seq.toArray
                with
                | :? IOException
                | :? UnauthorizedAccessException -> [||]

            for entry in entries do
                if visited < maximumVisited && results.Count < maximumResults then
                    visited <- visited + 1
                    let name = Path.GetFileName entry |> Option.ofObj |> Option.defaultValue ""
                    let isDirectory = Directory.Exists entry
                    let path = relative entry + (if isDirectory then "/" else "")

                    if path.Contains(query, StringComparison.OrdinalIgnoreCase) then
                        results.Add path

                    if isDirectory && not (skipped.Contains name) && not (name.StartsWith('.')) then
                        pending.Enqueue entry

        List.ofSeq results
