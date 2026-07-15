module Galatea.Runtime.SerializationTests

open System.Text.Json
open Expecto
open Galatea.Core
open Galatea.Runtime
open Galatea.Runtime.UnitTestSupport

let ``machine JSON accepts only strict objects with recursively unique members`` () =
    match MachineJson.parseObject "tool arguments" "{\"outer\":{\"value\":1},\"items\":[{\"ok\":true}]}" with
    | Error reason -> failtestf "a strict object should parse: %s" reason
    | Ok root ->
        Expect.equal root.ValueKind JsonValueKind.Object "the caller receives an object"
        Expect.equal (root.GetProperty("outer").GetProperty("value").GetInt32()) 1 "the returned element remains usable"

    let loneHighSurrogate = string (char 0xD800)

    for raw in
        [ ""
          "null"
          "[]"
          "{\"value\":1,\"value\":2}"
          "{\"outer\":{\"value\":1,\"value\":2}}"
          "{\"items\":[{\"value\":1,\"value\":2}]}"
          "{\"value\":1,\"\\u0076alue\":2}"
          "{\"\\uD800\":1}"
          "{\"" + loneHighSurrogate + "\":1}" ] do
        match MachineJson.parseObject "tool arguments" raw with
        | Ok _ -> failtestf "invalid machine JSON must be rejected: %s" raw
        | Error reason -> Expect.stringContains reason "tool arguments" "rejection keeps the caller's boundary identity"

let ``semantic events and state round-trip without operational artifacts`` () =
    let call = contract "first"

    let events =
        [ semanticInput (input "one" "hello")
          Reply
              [ ReplyPart.Content(Text "working")
                ReplyPart.ToolCall(call.contract, ToolArgs "{}") ]
          ToolResolved(
              ToolCallId(seq 2L, 0),
              Uncertain
                  { stage = ResponseReceived
                    code = "lost"
                    detail = "response lost"
                    evidence = None }
          ) ]

    for event in events do
        Expect.equal (Json.deserialize<Event> (Json.serialize event)) event "semantic event round-trips"

    let state1 = accepted State.initial events.[0]
    let state2 = accepted state1 events.[1]
    Expect.equal (Json.deserialize<State> (Json.serialize state2)) state2 "state round-trips"
    Expect.isFalse ((Json.serialize events.[1]).Contains "provider-private") "Reply has no provider artifact field"

let ``operational attempt records round-trip`` () =
    let modelAttempt =
        { id = "model-1"
          basedOn = seq 1L
          frameDigest = Digest "frame"
          model = modelBinding.identity
          provider = modelBinding.provider
          endpoint = modelBinding.endpoint
          credentialPrincipal = modelBinding.credentialPrincipal
          authorityRevision = authorityRevision
          catalogRevision = catalog.revision
          toolAuthorityRevision = authorityRevision
          bindingSetDigest = toolActivation.bindingSetDigest
          budgetCodeUnits = 1000
          progress = ModelAttemptProgress.Open }

    let effectAttempt =
        { callId = ToolCallId(seq 2L, 0)
          contract = (contract "first").contract
          args = ToolArgs "{}"
          implementationDigest = Digest "impl"
          authorityRevision = authorityRevision
          catalogRevision = catalog.revision
          bindingSetDigest = toolActivation.bindingSetDigest
          progress = EffectAttemptProgress.Open }

    Expect.equal (Json.deserialize<ModelAttempt> (Json.serialize modelAttempt)) modelAttempt "model attempt round-trips"

    Expect.equal
        (Json.deserialize<EffectAttempt> (Json.serialize effectAttempt))
        effectAttempt
        "effect attempt round-trips"

let tests =
    testList
        "Galatea.Runtime.SerializationTests"
        [ testList
              "unit"
              [ testCase
                    "machine JSON accepts only strict objects with recursively unique members"
                    ``machine JSON accepts only strict objects with recursively unique members``
                testCase
                    "semantic events and state round-trip without operational artifacts"
                    ``semantic events and state round-trip without operational artifacts``
                testCase "operational attempt records round-trip" ``operational attempt records round-trip`` ] ]
