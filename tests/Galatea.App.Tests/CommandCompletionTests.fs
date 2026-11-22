module Galatea.App.CommandCompletionTests

open Expecto
open Galatea.Tui

let private choice name =
    { name = name
      description = name
      disabledReason = None
      action = name }

let private choices = [ choice "copy"; choice "compact"; choice "continue" ]

let private update query =
    CommandCompletion.updateQuery query choices

let tests =
    testList
        "command completion"
        [ testList
              "unit"
              [ testCase "querying matches choices by prefix, description, and subsequence"
                <| fun _ ->
                    let initial = CommandCompletion.empty |> update "co"

                    Expect.equal
                        (CommandCompletion.matches initial |> List.map _.name)
                        [ "copy"; "compact"; "continue" ]
                        "prefix matches rank in order"

                    let narrowed = initial |> update "cm"

                    Expect.equal
                        (CommandCompletion.selected narrowed |> Option.map _.name)
                        (Some "compact")
                        "subsequence matches choice characters"

                    let exact = initial |> update "copy"

                    Expect.equal
                        (CommandCompletion.selected exact |> Option.map _.name)
                        (Some "copy")
                        "exact match selects case-insensitively"

                    let slashQuery = initial |> update "/copy"

                    Expect.isEmpty (CommandCompletion.matches slashQuery) "leading slash is not stripped in omni search"

                testCase "moving and updating query preserves selected choice when choices reorder"
                <| fun _ ->
                    let moved = CommandCompletion.empty |> update "" |> CommandCompletion.move 1

                    Expect.equal
                        (CommandCompletion.selected moved |> Option.map _.name)
                        (Some "compact")
                        "moving shifts selection"

                    Expect.equal
                        (moved |> CommandCompletion.move -5 |> CommandCompletion.index)
                        2
                        "moving backwards wraps across the list"

                    let reordered =
                        moved
                        |> CommandCompletion.updateQuery "" [ choice "continue"; choice "copy"; choice "compact" ]

                    Expect.equal
                        (CommandCompletion.selected reordered |> Option.map _.name)
                        (Some "compact")
                        "empty re-query retains selected identity across reorder"

                    let removed =
                        reordered
                        |> CommandCompletion.updateQuery "" [ choice "continue"; choice "copy" ]

                    Expect.equal
                        (CommandCompletion.selected removed |> Option.map _.name)
                        (Some "continue")
                        "removing selected choice resets selection to top" ] ]
