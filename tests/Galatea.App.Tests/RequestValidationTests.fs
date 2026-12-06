module Galatea.App.RequestValidationTests

open System
open Expecto
open Galatea.App.Common.ResultWorkflow

let tests =
    testList
        "request validation/unit"
        [
            testCase "refusal stops iteration and disposes acquired resources" (fun () ->
                let visited = ResizeArray<int>()
                let mutable disposed = false
                let mutable enumerationDisposed = false
                let mutable continued = false

                let inputs =
                    seq {
                        try
                            yield! [ 1; 2; 3 ]
                        finally
                            enumerationDisposed <- true
                    }

                let outcome =
                    result {
                        use _resource =
                            { new IDisposable with
                                member _.Dispose() = disposed <- true
                            }

                        for value in inputs do
                            visited.Add value
                            do! check (value < 2) "refused"

                        continued <- true
                        return 42
                    }

                Expect.equal outcome (Error "refused") "original refusal survives"
                Expect.sequenceEqual visited [ 1; 2 ] "no later input is visited"
                Expect.isFalse continued "no later effect runs"
                Expect.isTrue disposed "resource is disposed on refusal"
                Expect.isTrue enumerationDisposed "iterator is disposed on refusal")
            testCase "refusal ends while without another guard and runs finally" (fun () ->
                let mutable guards = 0
                let mutable cleaned = false

                let outcome =
                    result {
                        try
                            while (guards <- guards + 1
                                   guards <= 3) do
                                do! Error "stop"
                        finally
                            cleaned <- true
                    }

                Expect.equal outcome (Error "stop") "refusal is returned"
                Expect.equal guards 1 "guard effects stop with the loop"
                Expect.isTrue cleaned "cleanup runs on refusal")
            testCase "programming errors and cancellation escape unchanged after cleanup" (fun () ->
                for failure in
                    [
                        InvalidOperationException "bug" :> exn
                        OperationCanceledException "cancelled"
                    ] do
                    let mutable disposed = false
                    let mutable observed = None

                    try
                        result {
                            use _resource =
                                { new IDisposable with
                                    member _.Dispose() = disposed <- true
                                }

                            do raise failure
                            return ()
                        }
                        |> (ignore: Result<unit, string> -> unit)
                    with error ->
                        observed <- Some error

                    Expect.isTrue disposed "cleanup runs on exceptions"

                    Expect.isTrue
                        (observed |> Option.exists (fun e -> obj.ReferenceEquals(e, failure)))
                        "exception identity survives")
            testCase "validation traversals stop on refusal and skip absent values" (fun () ->
                let visited = ResizeArray<int>()

                let validate value =
                    visited.Add value
                    if value = 2 then Error "refused" else Ok(value * 10)

                Expect.equal (traverse validate [ 1; 2; 3 ]) (Error "refused") "first refusal survives"
                Expect.sequenceEqual visited [ 1; 2 ] "later validations have no effects"
                Expect.equal (traverseOption validate None) (Ok None) "no absent validation"
                Expect.sequenceEqual visited [ 1; 2 ] "optional absence has no effects"

                Expect.equal
                    (traverse (fun value -> (Ok(value * 10): Result<int, string>)) [ 1; 2; 3 ])
                    (Ok [ 10; 20; 30 ])
                    "order survives")
        ]
