module Galatea.Runtime.SerializationTests

open Expecto
open Galatea.Core
open Galatea.Runtime
open Galatea.Runtime.UnitTestSupport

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

    let state1, _ = Decide.decide State.initial events.[0]
    let state2, _ = Decide.decide state1 events.[1]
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
          budgetChars = 1000
          status = ModelOpen
          error = None
          replySeq = None }

    let effectAttempt =
        { callId = ToolCallId(seq 2L, 0)
          contract = (contract "first").contract
          args = ToolArgs "{}"
          implementationDigest = Digest "impl"
          authorityRevision = authorityRevision
          catalogRevision = catalog.revision
          bindingSetDigest = toolActivation.bindingSetDigest
          outcome = None
          quiescence = MayStillRun }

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
                    "semantic events and state round-trip without operational artifacts"
                    ``semantic events and state round-trip without operational artifacts``
                testCase "operational attempt records round-trip" ``operational attempt records round-trip`` ] ]
