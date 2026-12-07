module internal Galatea.Agent.HostHistoryTests

open System
open System.IO
open Expecto
open Galatea.Agent
open Galatea.TestSupport
open HostTestSupport

let historyTests =
    [
        testCaseTask "history returns one bounded inline SQL result through the host"
        <| fun () ->
            task {
                use f = fixture (fun c -> { c with inlineChars = 80 })
                let caller = createdIn f (settings PermissionMode.Ask)

                let! replies =
                    historyCalls f caller.id [ sqlCall "SELECT printf('%0500000d', 1) AS value" ]

                Expect.equal
                    (historyText replies.Head)
                    """{"columns":["value"],"rows":[],"truncated":true}"""
                    "oversized first cell"

                Expect.isFalse
                    (Directory.Exists(Path.Combine(f.store.SessionDirectory caller.id, "results")))
                    "no saved file"
            }

        testCaseTask "history bounds an execution error before recording and returning it"
        <| fun () ->
            task {
                use f = fixture (fun c -> { c with inlineChars = 12 })
                let caller = createdIn f (settings PermissionMode.Ask)
                let! replies = historyCalls f caller.id [ """{"action":"SELECT 1"}""" ]
                let outcome = Outcome.Failed "Use {\"sql\":\""
                let recorded = f.store.Tasks caller.id |> List.exactlyOne

                Expect.equal replies [ outcome ] "the model receives the bounded error"
                Expect.equal recorded.state (TaskState.Done outcome) "the stored task has the same bounded error"
            }

        testCaseTask "three history calls in one turn return their own rows"
        <| fun () ->
            task {
                use f = fixture id
                let caller = createdIn f (settings PermissionMode.Ask)
                let! replies = historyCalls f caller.id [ for n in 1..3 -> sqlCall $"SELECT %d{n}" ]

                let values =
                    replies
                    |> List.map (historyText >> historyRows >> (fun rows -> rows.[0].[0].GetInt32()))

                Expect.equal values [ 1; 2; 3 ] "one result per call in turn order"
            }
    ]
