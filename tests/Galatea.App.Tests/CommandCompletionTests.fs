module Galatea.App.CommandCompletionTests

open Expecto
open Galatea.Tui

let private choice command =
    { command = command
      name = command
      description = command
      disabledReason = None
      run = ignore }

let private choices = [ choice "copy"; choice "compact"; choice "continue" ]

let private update text cursor (completion: CommandCompletion) =
    completion.Update(text, cursor, choices)

let tests =
    testList
        "command completion"
        [ testList
              "unit"
              [ testCase "dismissing suggestions survives unrelated edits after the same command token"
                <| fun _ ->
                    let dismissed =
                        CommandCompletion()
                        |> update "/copy" 5
                        |> fun completion -> completion.Dismiss()

                    Expect.isFalse dismissed.Visible "Escape hides suggestions for the current token"

                    let edited =
                        dismissed.TextChanged("/copy first argument") |> update "/copy first argument" 5

                    Expect.isFalse edited.Visible "editing after the command name keeps the dismissal"

                    let editedAgain =
                        edited.TextChanged("/copy a different argument")
                        |> update "/copy a different argument" 5

                    Expect.isFalse editedAgain.Visible "later suffix edits do not revive suggestions"
                testCase "changing or deleting the command token resets dismissal"
                <| fun _ ->
                    let dismissed =
                        CommandCompletion()
                        |> update "/copy" 5
                        |> fun completion -> completion.Dismiss()

                    let changed = dismissed.TextChanged("/comp") |> update "/comp" 5

                    Expect.isTrue changed.Visible "changing the command token offers matching commands"

                    let deleted = dismissed.TextChanged("copy") |> update "copy" 4
                    Expect.isFalse deleted.Visible "removing the slash ends command completion"

                    let restored = deleted.TextChanged("/copy") |> update "/copy" 5
                    Expect.isTrue restored.Visible "restoring a command after deletion starts a new token" ] ]
