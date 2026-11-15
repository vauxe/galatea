module Galatea.App.CommandCompletionTests

open Expecto
open Galatea.Tui

let private choice name =
    { name = name
      description = name
      disabledReason = None
      run = ignore }

let private choices = [ choice "copy"; choice "compact"; choice "continue" ]

let private update query (completion: CommandCompletion) = completion.UpdateQuery(query, choices)

let tests =
    testList
        "command completion"
        [ testList
              "unit"
              [ testCase "querying matches choices by prefix, description, and subsequence"
                <| fun _ ->
                    let initial = CommandCompletion() |> update "co"

                    Expect.equal
                        (initial.Matches |> Array.map _.name)
                        [| "copy"; "compact"; "continue" |]
                        "prefix matches rank in order"

                    let narrowed = initial |> update "cm"

                    Expect.equal
                        (narrowed.Selected |> Option.map _.name)
                        (Some "compact")
                        "subsequence matches choice characters"

                    let exact = initial |> update "copy"

                    Expect.equal
                        (exact.Selected |> Option.map _.name)
                        (Some "copy")
                        "exact match selects case-insensitively"

                    let slashQuery = initial |> update "/copy"

                    Expect.isEmpty slashQuery.Matches "leading slash is not stripped in omni search"

                testCase "moving and updating query preserves selected choice when choices reorder"
                <| fun _ ->
                    let moved = (CommandCompletion() |> update "").Move 1
                    Expect.equal (moved.Selected |> Option.map _.name) (Some "compact") "Move shifts selection"

                    let reordered =
                        moved.UpdateQuery("", [ choice "continue"; choice "copy"; choice "compact" ])

                    Expect.equal
                        (reordered.Selected |> Option.map _.name)
                        (Some "compact")
                        "empty re-query retains selected identity across reorder"

                    let removed = reordered.UpdateQuery("", [ choice "continue"; choice "copy" ])

                    Expect.equal
                        (removed.Selected |> Option.map _.name)
                        (Some "continue")
                        "removing selected choice resets selection to top" ] ]
