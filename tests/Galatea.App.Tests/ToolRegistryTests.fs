module Galatea.App.ToolRegistryTests

open System.Threading.Tasks
open Expecto
open Galatea.App
open Galatea.Core
open Galatea.Runtime

let private requireOk label =
    function
    | Ok value -> value
    | Error error -> failtestf "%s failed: %A" label error

let private handler name =
    { adapter = name
      fingerprint = CapabilityFingerprint.derive [ name ]
      replayPolicy = ReplayPolicy.Repeatable
      createsResultEvent = true
      exclusionKey = fun _ _ -> Ok None
      reconcile = None
      execute = fun _ _ _ -> Task.FromResult(CallOutcome.Returned None) }

let private registration name description schema =
    { name = name
      description = description
      inputSchema = schema
      handler = handler name }

let ``registry derives exact contracts and resolves their handlers`` () =
    let registry =
        ToolRegistry.tryCreate
            2
            1024L
            4096L
            [ registration "zeta" "Zeta tool." "{\"type\":\"object\"}"
              registration "alpha" "Alpha tool." "{\"type\":\"object\",\"properties\":{}}" ]
        |> requireOk "registry"

    let publications = ToolRegistry.publications registry

    Expect.sequenceEqual
        (publications
         |> List.map (
             ToolPublication.contract
             >> ToolContractKey.name
             >> NonBlankText.text
             >> ExactText.value
         ))
        [ "alpha"; "zeta" ]
        "publication order is deterministic"

    for publication in publications do
        let contract = ToolPublication.contract publication
        let resolved = ToolRegistry.resolve contract registry
        Expect.isSome resolved "every published contract has one handler"

    Expect.equal
        (ToolRegistry.permissions registry |> DecisionPermissions.values |> Set.ofList)
        (publications
         |> List.map (ToolPublication.contract >> Capability.Tool >> DecisionPermission.Call)
         |> Set.ofList)
        "the offered capabilities are exactly the published contracts"

let ``registry rejects ambiguous or malformed publications`` () =
    Expect.isError
        (ToolRegistry.tryCreate 0 1024L 4096L [ registration "one" "One." "{}" ])
        "the registry has one count bound"

    Expect.isError
        (ToolRegistry.tryCreate 2 1024L 4096L [ registration "same" "One." "{}"; registration "same" "Two." "{}" ])
        "model-facing names are unique"

    Expect.isError
        (ToolRegistry.tryCreate 1 1024L 4096L [ registration "broken" "Broken." "[]" ])
        "a tool schema must be a JSON object"

    let invalidHandler =
        { registration "tool" "Tool." "{}" with
            handler = handler (String.replicate 257 "x") }

    Expect.isError
        (ToolRegistry.tryCreate 1 1024L 4096L [ invalidHandler ])
        "the handler identity must be valid before registration"

let ``contract digest changes with the published interface`` () =
    let contract description =
        ToolRegistry.tryCreate 1 1024L 4096L [ registration "search" description "{}" ]
        |> requireOk "registry"
        |> ToolRegistry.publications
        |> List.exactlyOne
        |> ToolPublication.contract

    Expect.notEqual
        (contract "Search files.")
        (contract "Search records.")
        "a call cannot silently bind to a changed interface"

let tests =
    testList
        "Galatea.App.ToolRegistryTests"
        [ testList
              "unit"
              [ testCase
                    "registry derives exact contracts and resolves their handlers"
                    ``registry derives exact contracts and resolves their handlers``
                testCase
                    "registry rejects ambiguous or malformed publications"
                    ``registry rejects ambiguous or malformed publications``
                testCase
                    "contract digest changes with the published interface"
                    ``contract digest changes with the published interface`` ] ]
