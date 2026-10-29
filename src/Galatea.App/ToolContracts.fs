namespace Galatea.App

open Galatea.Core

/// Shared declaration construction for built-in tools.
module internal ToolContracts =
    let declaration name description schema =
        ToolDeclaration.create name description (ExactText.tryCreate 65_536L schema |> Failures.require)
