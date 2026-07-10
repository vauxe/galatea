module Galatea.Core.UnitTests

open Expecto
open Galatea.Core

let private seq n = SemanticSeq n
let private inputId n = InputId n
let private principal n = Principal n

let private contract name =
    { name = ToolName name
      contractDigest = Digest("contract:" + name) }

let private call replySeq index name =
    ReplyPart.ToolCall(ToolCallId(seq replySeq, index), contract name, ToolArgs "{}")

let private turn basedOn =
    { basedOn = seq basedOn
      frameDigest = Digest "frame"
      model = ModelIdentity "model"
      catalogRevision = CatalogRevision "catalog" }

let private input n text =
    Input(inputId n, principal "person", [ Text text ])

let private reply basedOn parts = Reply(turn basedOn, parts)

let private returned text = Returned [ Text text ]

let ``an input makes a model step due`` () =
    let state, command = Decide.decide State.initial (input "one" "hello")
    Expect.equal state.head (seq 1L) "the semantic head advances"
    Expect.isTrue (Decide.due state) "the model owes a reply"
    Expect.isNone command "input does not dispatch a tool"

let ``a call-free reply rests when it observed the current frontier`` () =
    let state1, _ = Decide.decide State.initial (input "one" "hello")

    let state2, command =
        Decide.decide state1 (reply 1L [ ReplyPart.Content(Text "done") ])

    Expect.equal state2.head (seq 2L) "the reply commits next"
    Expect.isFalse (Decide.due state2) "nothing newer than the observed frontier is owed"
    Expect.isNone command "speaking is not a command"

let ``input appended after a model frontier remains due after its reply`` () =
    let state1, _ = Decide.decide State.initial (input "one" "first")

    let state2, _ =
        Decide.decide state1 (input "two" "arrived while the model was running")

    let state3, _ =
        Decide.decide state2 (reply 1L [ ReplyPart.Content(Text "answer to first") ])

    Expect.isTrue (Decide.due state3) "the reply cannot settle input it did not observe"

let ``calls in one reply execute serially in reply order`` () =
    let state1, _ = Decide.decide State.initial (input "one" "go")

    let state2, first =
        Decide.decide state1 (reply 1L [ call 2L 0 "first"; call 2L 1 "second"; call 2L 2 "third" ])

    Expect.equal
        first
        (Some(CallTool(ToolCallId(seq 2L, 0), contract "first", ToolArgs "{}")))
        "only the first call is dispatched"

    let state3, second =
        Decide.decide state2 (ToolResolved(ToolCallId(seq 2L, 0), returned "one"))

    Expect.equal
        second
        (Some(CallTool(ToolCallId(seq 2L, 1), contract "second", ToolArgs "{}")))
        "the second call starts only after the first is terminal"

    let state4, third =
        Decide.decide
            state3
            (ToolResolved(
                ToolCallId(seq 2L, 1),
                Uncertain
                    { stage = ResponseReceived
                      code = "connection_lost"
                      detail = "response was lost"
                      evidence = None }
            ))

    Expect.equal
        third
        (Some(CallTool(ToolCallId(seq 2L, 2), contract "third", ToolArgs "{}")))
        "uncertainty does not cancel later unconditional calls"

    let state5, none =
        Decide.decide
            state4
            (ToolResolved(
                ToolCallId(seq 2L, 2),
                Refused
                    { code = "denied"
                      detail = "not authorized" }
            ))

    Expect.isNone none "the batch is complete"
    Expect.isTrue (Decide.due state5) "terminal results make the next model step due"

let ``an out-of-order tool outcome is absorbed`` () =
    let state1, _ = Decide.decide State.initial (input "one" "go")

    let state2, _ =
        Decide.decide state1 (reply 1L [ call 2L 0 "first"; call 2L 1 "second" ])

    let state3, command =
        Decide.decide state2 (ToolResolved(ToolCallId(seq 2L, 1), returned "too early"))

    Expect.equal state3 state2 "semantic order is unchanged"
    Expect.isNone command "no later call can skip the open head call"

let private emptyCatalog =
    { revision = CatalogRevision "empty"
      tools = [] }

let private genesis constitution pinned =
    { constitution = constitution
      pinned = pinned }

let ``assemble returns Overflow when mandatory frame cannot fit`` () =
    match Assemble.assemble { chars = 3 } (genesis [ Text "required" ] []) emptyCatalog [] with
    | Overflow overflow ->
        Expect.isGreaterThan overflow.requiredChars overflow.budgetChars "the exact overage is reported"
    | Fit _ -> failtest "an unschedulable standing frame must not be silently trimmed"

let ``assemble trims only whole old messages and marks elision`` () =
    let events =
        [ input "one" "old"
          input "two" "new"
          reply 2L [ ReplyPart.Content(Text "answer") ] ]

    match Assemble.assemble { chars = 120 } (genesis [] []) emptyCatalog events with
    | Overflow _ -> failtest "the bounded tail should fit"
    | Fit prompt ->
        Expect.equal prompt.basedOn (seq 3L) "the view records the highest semantic sequence included"
        Expect.isLessThanOrEqual (Assemble.inputChars prompt) 120 "the complete prompt fits its budget"

let ``assemble keeps a tool call and outcome in one closed window`` () =
    let callId = ToolCallId(seq 3L, 0)

    let events =
        [ input "old" (String.replicate 500 "x")
          input "go" "go"
          reply 2L [ call 3L 0 "first" ]
          ToolResolved(callId, returned "done") ]

    match Assemble.assemble { chars = 140 } (genesis [] []) emptyCatalog events with
    | Overflow _ -> failtest "the closed recent interaction should fit"
    | Fit prompt ->
        let parts = prompt.recent |> List.collect _.content

        Expect.isTrue
            (parts
             |> List.exists (function
                 | MessagePart.ToolCall(id, _, _) -> id = callId
                 | _ -> false))
            "call is present"

        Expect.isTrue
            (parts
             |> List.exists (function
                 | MessagePart.ToolResult(id, _) -> id = callId
                 | _ -> false))
            "outcome is present"

        Expect.isFalse
            (parts
             |> List.exists (function
                 | MessagePart.Content(Text text) -> text = String.replicate 500 "x"
                 | _ -> false))
            "old content is elided"

let ``overflow reports the complete smallest closed tool window`` () =
    let callId = ToolCallId(seq 2L, 0)

    let events =
        [ input "old" (String.replicate 20000 "x")
          reply 1L [ call 2L 0 "first" ]
          ToolResolved(callId, returned "done") ]

    let required =
        match Assemble.assemble { chars = 1000 } (genesis [] []) emptyCatalog events with
        | Overflow _ -> failtest "the elision marker and closed tool window should fit"
        | Fit prompt -> Assemble.inputChars prompt

    match Assemble.assemble { chars = required - 1 } (genesis [] []) emptyCatalog events with
    | Fit _ -> failtest "the complete closed tool window cannot fit"
    | Overflow overflow ->
        Expect.equal overflow.requiredChars required "requiredChars includes both the call and its outcome"

let ``tool contracts and catalog revisions are content addressed`` () =
    let a =
        ToolDefinition.create (ToolName "read") "read a file" (Some "{\"type\":\"object\"}")

    let b =
        ToolDefinition.create (ToolName "read") "read a file" (Some "{\"type\":\"object\"}")

    let changed =
        ToolDefinition.create (ToolName "read") "read bytes" (Some "{\"type\":\"object\"}")

    Expect.equal a.contract b.contract "identical public contracts have one identity"
    Expect.notEqual a.contract changed.contract "public contract changes alter identity"
    Expect.equal (ToolCatalog.create [ a ]).revision (ToolCatalog.create [ b ]).revision "catalog identity is stable"

let ``canonical contract identity separates control characters and field boundaries`` () =
    let left = ToolDefinition.create (ToolName "read") "a\u0000b" (Some "c")
    let right = ToolDefinition.create (ToolName "read") "a" (Some "b\u0000c")

    Expect.notEqual left.contract right.contract "distinct structured contracts must not share an identity"

    Expect.notEqual
        (ToolDefinition.create (ToolName "read") "same" None).contract
        (ToolDefinition.create (ToolName "read") "same" (Some "")).contract
        "schema absence and an explicitly empty schema are distinct"

let ``uncertain outcome projection preserves stage code detail and evidence`` () =
    let outcome =
        Uncertain
            { stage = Cleanup
              code = "lost"
              detail = "the result disappeared"
              evidence =
                Some
                    { hash = String.replicate 64 "a"
                      mediaType = "text/plain"
                      byteLength = 12L } }

    match ToolOutcome.project outcome with
    | [ Text text; Text evidence ] ->
        Expect.stringContains text "stage=cleanup" "stage is visible"
        Expect.stringContains text "code=lost" "code is visible"
        Expect.stringContains text "the result disappeared" "detail is visible"
        Expect.stringContains evidence "mediaType=text/plain" "non-image evidence remains a recallable blob handle"
    | parts -> failtestf "unexpected projection: %A" parts

let ``provider artifacts change the exact frame digest without becoming semantic content`` () =
    let events = [ input "one" "hello"; reply 1L [ ReplyPart.Content(Text "answer") ] ]

    match Assemble.assemble { chars = 1000 } (genesis [] []) emptyCatalog events with
    | Overflow _ -> failtest "the prompt should fit"
    | Fit prompt ->
        let enriched =
            Assemble.withArtifacts { chars = 1000 } (Map.ofList [ seq 2L, "private-continuation" ]) prompt

        Expect.notEqual enriched.frameDigest prompt.frameDigest "the digest binds the actual provider view"
        Expect.equal enriched.recent.[1].artifact (Some "private-continuation") "artifact is view metadata"

        Expect.equal
            events
            [ input "one" "hello"; reply 1L [ ReplyPart.Content(Text "answer") ] ]
            "semantic input is unchanged"

let ``artifact absence and an explicitly empty artifact have distinct frame digests`` () =
    let events = [ input "one" "hello"; reply 1L [ ReplyPart.Content(Text "answer") ] ]

    match Assemble.assemble { chars = 1000 } (genesis [] []) emptyCatalog events with
    | Overflow _ -> failtest "the prompt should fit"
    | Fit prompt ->
        let changed =
            Assemble.withArtifacts { chars = 1000 } (Map.ofList [ seq 2L, "" ]) prompt

        Expect.notEqual
            changed.frameDigest
            prompt.frameDigest
            "option presence changes the provider view and therefore its lineage digest"

let tests =
    testList
        "Galatea.Core.UnitTests"
        [ testList
              "unit"
              [ testCase "an input makes a model step due" ``an input makes a model step due``
                testCase
                    "a call-free reply rests when it observed the current frontier"
                    ``a call-free reply rests when it observed the current frontier``
                testCase
                    "input appended after a model frontier remains due after its reply"
                    ``input appended after a model frontier remains due after its reply``
                testCase
                    "calls in one reply execute serially in reply order"
                    ``calls in one reply execute serially in reply order``
                testCase "an out-of-order tool outcome is absorbed" ``an out-of-order tool outcome is absorbed``
                testCase
                    "assemble returns Overflow when mandatory frame cannot fit"
                    ``assemble returns Overflow when mandatory frame cannot fit``
                testCase
                    "assemble trims only whole old messages and marks elision"
                    ``assemble trims only whole old messages and marks elision``
                testCase
                    "assemble keeps a tool call and outcome in one closed window"
                    ``assemble keeps a tool call and outcome in one closed window``
                testCase
                    "overflow reports the complete smallest closed tool window"
                    ``overflow reports the complete smallest closed tool window``
                testCase
                    "tool contracts and catalog revisions are content addressed"
                    ``tool contracts and catalog revisions are content addressed``
                testCase
                    "canonical contract identity separates control characters and field boundaries"
                    ``canonical contract identity separates control characters and field boundaries``
                testCase
                    "uncertain outcome projection preserves stage code detail and evidence"
                    ``uncertain outcome projection preserves stage code detail and evidence``
                testCase
                    "provider artifacts change the exact frame digest without becoming semantic content"
                    ``provider artifacts change the exact frame digest without becoming semantic content``
                testCase
                    "artifact absence and an explicitly empty artifact have distinct frame digests"
                    ``artifact absence and an explicitly empty artifact have distinct frame digests`` ] ]
