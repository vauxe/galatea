namespace Galatea.Runtime

open System
open System.IO
open Galatea.Core

module internal Authority =
    let within (root: string) (path: string) =
        if not (Path.IsPathFullyQualified root && Path.IsPathFullyQualified path) then
            false
        else
            let relative = Path.GetRelativePath(Path.GetFullPath root, Path.GetFullPath path)

            relative <> ".."
            && not (Path.IsPathFullyQualified relative)
            && not (relative.StartsWith(".." + string Path.DirectorySeparatorChar, StringComparison.Ordinal))

    let intersect left right =
        [ for first in left do
              for second in right do
                  if within first second then
                      yield second
                  elif within second first then
                      yield first ]
        |> List.distinct

    let inheritScope (parent: SessionBinding) (child: SessionBinding) =
        { child with
            tools = Set.intersect child.tools parent.tools
            readScope = intersect child.readScope parent.readScope
            writeScope = intersect child.writeScope parent.writeScope }

    let validateChild (parent: SessionBinding) (child: SessionBinding) =
        let covered inherited requested =
            requested
            |> List.forall (fun path -> inherited |> List.exists (fun root -> within root path))

        if
            not (Set.isSubset child.tools parent.tools)
            || not (covered parent.readScope child.readScope)
            || not (covered parent.writeScope child.writeScope)
        then
            Dispatch.reject "A child cannot widen inherited tools or file authority."

        if
            not (Path.IsPathFullyQualified child.workingDirectory)
            || (child.workingDirectory <> parent.workingDirectory
                && not (covered parent.readScope [ child.workingDirectory ]))
        then
            Dispatch.reject "The child working directory is outside inherited authority."

        if String.IsNullOrWhiteSpace child.model || child.dialect <> parent.dialect then
            Dispatch.reject "This delegation requires a model binding available to the parent."
