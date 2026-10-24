namespace Galatea.App

open Galatea.Core
open Galatea.Runtime

/// Shared declarations and publication rules for built-in tools.
module internal ToolContracts =
    let publication =
        { alwaysOffered = set [ "status"; "open" ]
          discoveryTool = Some "tools" }


    let declaration name description schema =
        ToolDeclaration.create name description (ExactText.tryCreate 65_536L schema |> Failures.require)
