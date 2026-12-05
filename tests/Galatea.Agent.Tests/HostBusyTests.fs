module internal Galatea.Agent.HostBusyTests

open System
open Expecto
open Galatea.Agent
open Galatea.TestSupport
open HostTestSupport

let tests =
    testList
        "busy/e2e"
        [
            testCaseTask "an active model step keeps the host busy without a task"
            <| fun () ->
                task {
                    use f = fixture id
                    let s = createdIn f (settings PermissionMode.Ask)
                    Expect.isFalse (f.host.Busy()) "an empty host is idle"
                    f.model.Block()
                    send f s.id "block a step"
                    do! eventually (fun () -> not f.model.Requests.IsEmpty) "the model step started"
                    Expect.isEmpty (f.store.Tasks s.id) "the step has not called any tools"
                    Expect.isTrue (f.host.Busy()) "the active step keeps the host busy"
                    f.host.Interrupt s.id
                    do! settle f
                    Expect.isFalse (f.host.Busy()) "interruption ends the step"
                }
        ]
