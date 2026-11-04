namespace Galatea.Runtime

open System
open System.IO
open Galatea.Core

module internal ChildBinding =
    let inheritTools (parent: SessionBinding) (child: SessionBinding) =
        { child with
            tools = Set.intersect child.tools parent.tools }

    let validateChild (parent: SessionBinding) (child: SessionBinding) =
        if not (Set.isSubset child.tools parent.tools) then
            Dispatch.reject "A child cannot select tools unavailable to its parent."

        if not (Path.IsPathFullyQualified child.workingDirectory) then
            Dispatch.reject "The child working directory must be absolute."

        if String.IsNullOrWhiteSpace child.model || child.dialect <> parent.dialect then
            Dispatch.reject "This delegation requires a model binding available to the parent."
