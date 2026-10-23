namespace Galatea.App

open Galatea.Core
open Galatea.Runtime

/// Shared helpers for declaring built-in tools and their execution fingerprints.
module internal ToolContracts =
    let publication =
        { alwaysOffered = set [ "status"; "recall"; "open" ]
          discoveryTool = Some "tools" }


    let fingerprint values =
        Canonical.encodeFields values
        |> Utf8.encode
        |> ContentDigest.compute
        |> ContentDigest.toText

    let declaration name description schema =
        ToolDeclaration.create name description (ExactText.tryCreate 65_536L schema |> Failures.require)
