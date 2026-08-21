module Galatea.Runtime.AgentContentStoreTests

open System
open System.IO
open Expecto
open Galatea.Core
open Galatea.Runtime

let private requireOk label =
    function
    | Ok value -> value
    | Error error -> failtestf "%s failed: %A" label error

let private directory () =
    Path.Combine(Path.GetTempPath(), "galatea-content-store-test-" + Guid.NewGuid().ToString("N"))

let ``published content is addressed and validated by its digest`` () =
    use store = AgentStore.create (directory ()) [| 0uy |] 1L |> requireOk "create"
    let bytes = [| 0uy; 1uy; 2uy; 255uy |]

    let reference =
        AgentContentStore.publish 1024L 2L store "application/octet-stream" bytes
        |> requireOk "publish"

    Expect.equal (AgentContentStore.read 1024L store reference |> requireOk "read") bytes "exact bytes round-trip"

    let digest = reference |> ExactContentRef.digest |> ContentDigest.toText

    Expect.isSome (AgentStore.readContentObject store digest |> requireOk "catalog") "one digest has one catalog row"

    AgentContentStore.publish 1024L 3L store "application/octet-stream" bytes
    |> requireOk "publish again"
    |> ignore

    Expect.isSome
        (AgentStore.readContentObject store digest |> requireOk "catalog after repeat")
        "publishing the same value is idempotent"

let tests =
    testList
        "Galatea.Runtime.AgentContentStoreTests"
        [ testList
              "unit"
              [ testCase
                    "published content is addressed and validated by its digest"
                    ``published content is addressed and validated by its digest`` ] ]
