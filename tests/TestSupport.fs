module Galatea.TestSupport

// Shared runner configuration, linked into all three test projects.

open Expecto

let validateKnownTestFilter (argv: string[]) : int option =
    let known = set [ "unit"; "integration"; "e2e"; "live" ]
    let expected = "unit|integration|e2e|live"

    let rec scan i =
        if i >= argv.Length then
            None
        elif argv.[i] = "--filter-test-list" then
            let value = if i + 1 < argv.Length then argv.[i + 1] else ""

            if Set.contains value known then
                scan (i + 2)
            else
                Some value
        else
            scan (i + 1)

    match scan 0 with
    | Some value ->
        eprintfn "unknown --filter-test-list '%s' (expected: %s)" value expected
        Some 2
    | None -> None

let expectoDefaults = [ Sequenced; No_Spinner; Colours 0 ]
