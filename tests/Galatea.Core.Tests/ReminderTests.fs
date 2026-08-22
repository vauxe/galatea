module Galatea.Core.ReminderTests

open Expecto
open Galatea.Core

let private requireOk label =
    function
    | Ok value -> value
    | Error error -> failtestf "%s failed: %A" label error

let private instant milliseconds = Instant milliseconds

let ``absolute and relative due times resolve once at admission`` () =
    let acceptedAt = instant 1_000L

    Expect.equal
        (ReminderDue.resolve acceptedAt (ReminderDue.Absolute(instant 500L))
         |> requireOk "absolute due time")
        (instant 500L)
        "an absolute due time preserves its instant"

    Expect.equal
        (ReminderDue.resolve acceptedAt (ReminderDue.Relative 250L)
         |> requireOk "relative due time")
        (instant 1_250L)
        "a relative delay resolves from admission time"

    Expect.isError (ReminderDue.resolve acceptedAt (ReminderDue.Relative -1L)) "a delay cannot be negative"

let ``reminder keys are bounded stable caller identities`` () =
    let key = ReminderKey.tryCreate "morning-briefing" |> requireOk "reminder key"

    Expect.equal (ReminderKey.value key) "morning-briefing" "the exact key is retained"

    Expect.equal
        (ReminderKey.tryCreate "morning-briefing" |> requireOk "same reminder key")
        key
        "the caller can reproduce a reminder identity"

    [ ""; " white space "; "UPPER"; String.replicate 65 "a" ]
    |> List.iter (fun value -> Expect.isError (ReminderKey.tryCreate value) (sprintf "'%s' is not a key" value))

let tests =
    testList
        "Galatea.Core.ReminderTests"
        [ testList
              "unit"
              [ testCase
                    "absolute and relative due times resolve once at admission"
                    ``absolute and relative due times resolve once at admission``
                testCase
                    "reminder keys are bounded stable caller identities"
                    ``reminder keys are bounded stable caller identities`` ] ]
