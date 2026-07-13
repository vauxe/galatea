module Galatea.Core.UnitTests

open Expecto
open Galatea.Core

let private seq n = SemanticSeq n
let private principal n = Principal n

let private contract name =
    { name = ToolName name
      contractDigest = Digest("contract:" + name) }

let private call name =
    ReplyPart.ToolCall(contract name, ToolArgs "{}")

let private input _ text =
    Input(principal "person", [ Text text ])

let private reply _ parts = Reply parts

let private returned text = ToolOutcome.returned [ Text text ]

let ``an input makes a model step due`` () =
    let state, command = Decide.decide State.initial (input "one" "hello")
    Expect.equal state.head (seq 1L) "the semantic head advances"
    Expect.isTrue (Decide.due state) "the model owes a reply"
    Expect.isNone command "input does not dispatch a tool"

let ``a call-free reply rests when a model step is due`` () =
    let state1, _ = Decide.decide State.initial (input "one" "hello")

    let state2, command =
        Decide.decide state1 (reply 1L [ ReplyPart.Content(Text "done") ])

    Expect.equal state2.head (seq 2L) "the reply commits next"
    Expect.isFalse (Decide.due state2) "the reply settled the exact semantic head"
    Expect.isNone command "speaking is not a command"

let ``a reply is absorbed when no model step is due`` () =
    let state, command =
        Decide.decide State.initial (reply 0L [ ReplyPart.Content(Text "unsolicited") ])

    Expect.equal state State.initial "an unsolicited reply cannot enter semantic history"
    Expect.isNone command "an absorbed reply emits no command"

let ``calls in one reply execute serially in reply order`` () =
    let state1, _ = Decide.decide State.initial (input "one" "go")

    let state2, first =
        Decide.decide state1 (reply 1L [ call "first"; call "second"; call "third" ])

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

    let state2, _ = Decide.decide state1 (reply 1L [ call "first"; call "second" ])

    let state3, command =
        Decide.decide state2 (ToolResolved(ToolCallId(seq 2L, 1), returned "too early"))

    Expect.equal state3 state2 "semantic order is unchanged"
    Expect.isNone command "no later call can skip the open head call"

let ``input cannot interleave an open tool continuation`` () =
    let state1, _ = Decide.decide State.initial (input "one" "go")
    let state2, _ = Decide.decide state1 (reply 1L [ call "first" ])

    let state3, command =
        Decide.decide state2 (input "too-early" "must remain outside semantic history")

    Expect.equal state3 state2 "the open semantic cycle retains exclusive admission"
    Expect.isNone command "queued ingress cannot emit a semantic command"

let private emptyCatalog =
    { revision = CatalogRevision "empty"
      tools = [] }

let private genesis constitution = { constitution = constitution }
let private standing pinned = StandingMaterial pinned

let ``assemble returns Overflow when mandatory frame cannot fit`` () =
    match Assemble.assemble { chars = 3 } (genesis [ Text "required" ]) (standing []) emptyCatalog [] with
    | Overflow overflow ->
        Expect.isGreaterThan overflow.requiredChars overflow.budgetChars "the exact overage is reported"
    | Fit _ -> failtest "an unschedulable standing frame must not be silently trimmed"

let ``assemble trims only whole old groups and marks elision`` () =
    let events =
        [ input "one" (String.replicate 5000 "x")
          reply 1L [ ReplyPart.Content(Text "old answer") ]
          input "two" "new"
          reply 3L [ ReplyPart.Content(Text "answer") ] ]

    match Assemble.assemble { chars = 1000 } (genesis []) (standing []) emptyCatalog events with
    | Overflow _ -> failtest "the bounded tail should fit"
    | Fit prompt ->
        Expect.equal prompt.basedOn (seq 4L) "the view records the highest semantic sequence included"
        Expect.isLessThanOrEqual (Assemble.inputChars prompt) 1000 "the complete prompt fits its budget"

        Expect.equal
            prompt.elision
            (Some { omitted = { first = seq 1L; last = seq 1L } })
            "the cut names the exact omitted semantic prefix"

        Expect.isFalse
            (prompt.recent |> List.exists (fun message -> message.source.IsNone))
            "projection metadata must not masquerade as a semantic user message"

let ``assemble can elide an older input while a model step remains due`` () =
    let events =
        [ input "first" (String.replicate 5000 "x"); input "continuation" "continue" ]

    match Assemble.assemble { chars = 1000 } (genesis []) (standing []) emptyCatalog events with
    | Overflow _ -> failtest "the latest independent input should fit"
    | Fit prompt ->
        Expect.equal
            prompt.elision
            (Some { omitted = { first = seq 1L; last = seq 1L } })
            "the older input is an independently elidable semantic group"

        Expect.equal (prompt.recent |> List.choose _.source) [ seq 2L ] "the explicit continuation remains visible"

let ``assemble can elide older groups during a long tool cadence`` () =
    let firstCall = ToolCallId(seq 2L, 0)
    let latestFirstCall = ToolCallId(seq 4L, 0)
    let latestSecondCall = ToolCallId(seq 4L, 1)

    let events =
        [ input "go" "go"
          reply 1L [ call "first" ]
          ToolResolved(firstCall, returned (String.replicate 5000 "x"))
          reply 3L [ call "latest-first"; call "latest-second" ]
          ToolResolved(latestFirstCall, returned "first done")
          ToolResolved(latestSecondCall, returned "second done") ]

    match Assemble.assemble { chars = 1000 } (genesis []) (standing []) emptyCatalog events with
    | Overflow _ -> failtest "the latest closed reply and tool outcome should fit"
    | Fit prompt ->
        Expect.equal
            prompt.elision
            (Some { omitted = { first = seq 1L; last = seq 3L } })
            "older append-order groups are elided without waiting for Rest"

        Expect.equal
            (prompt.recent |> List.choose _.source)
            [ seq 4L; seq 5L; seq 6L ]
            "the reply and its ordered outcomes remain one semantic group"

let ``the frame charge includes empty message structure`` () =
    let emptyMessage =
        { source = Some(seq 1L)
          role = Agent
          content = []
          artifact = None }

    Expect.isGreaterThan (Assemble.messageLength emptyMessage) 0 "an attributed role and source are not free"

let ``assemble keeps a tool call and outcome in one closed window`` () =
    let callId = ToolCallId(seq 4L, 0)

    let events =
        [ input "old" (String.replicate 5000 "x")
          reply 1L [ ReplyPart.Content(Text "old answer") ]
          input "go" "go"
          reply 3L [ call "first" ]
          ToolResolved(callId, returned "done") ]

    match Assemble.assemble { chars = 1000 } (genesis []) (standing []) emptyCatalog events with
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

let ``assemble never cuts a reply from its tool outcomes`` () =
    let callId = ToolCallId(seq 4L, 0)

    let events =
        [ input "old" (String.replicate 5000 "x")
          reply 1L [ ReplyPart.Content(Text "old answer") ]
          input "current" (String.replicate 500 "y")
          reply 3L [ call "work" ]
          ToolResolved(callId, returned "done") ]

    for budget in 1..8000 do
        match Assemble.assemble { chars = budget } (genesis []) (standing []) emptyCatalog events with
        | Overflow _ -> ()
        | Fit prompt ->
            let sources = prompt.recent |> List.choose _.source |> Set.ofList

            Expect.equal
                (Set.contains (seq 4L) sources)
                (Set.contains (seq 5L) sources)
                "a reply and its ordered tool outcomes are one indivisible semantic group"

let ``overflow reports the complete smallest closed tool window`` () =
    let callId = ToolCallId(seq 2L, 0)

    let events =
        [ input "old" (String.replicate 20000 "x")
          reply 1L [ call "first" ]
          ToolResolved(callId, returned "done") ]

    let required =
        match Assemble.assemble { chars = 1000 } (genesis []) (standing []) emptyCatalog events with
        | Overflow _ -> failtest "the elision marker and closed tool window should fit"
        | Fit prompt -> Assemble.inputChars prompt

    match Assemble.assemble { chars = required - 1 } (genesis []) (standing []) emptyCatalog events with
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
    | [ Text text; Referenced evidence ] ->
        Expect.stringContains text "stage=cleanup" "stage is visible"
        Expect.stringContains text "code=lost" "code is visible"
        Expect.stringContains text "the result disappeared" "detail is visible"
        Expect.equal evidence.blob.mediaType "text/plain" "non-image evidence remains a typed blob handle"
    | parts -> failtestf "unexpected projection: %A" parts

let ``provider artifacts change the exact frame digest without becoming semantic content`` () =
    let events = [ input "one" "hello"; reply 1L [ ReplyPart.Content(Text "answer") ] ]

    match Assemble.assemble { chars = 1000 } (genesis []) (standing []) emptyCatalog events with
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

    match Assemble.assemble { chars = 1000 } (genesis []) (standing []) emptyCatalog events with
    | Overflow _ -> failtest "the prompt should fit"
    | Fit prompt ->
        let changed =
            Assemble.withArtifacts { chars = 1000 } (Map.ofList [ seq 2L, "" ]) prompt

        Expect.notEqual
            changed.frameDigest
            prompt.frameDigest
            "option presence changes the provider view and therefore its lineage digest"

let ``core content and elision projections do not name an App retrieval tool`` () =
    let reference =
        { blob =
            { hash = String.replicate 64 "a"
              mediaType = "text/plain"
              byteLength = 12L }
          preview = "preview" }

    let prompt =
        { system = [ Referenced reference ]
          elision = Some { omitted = { first = seq 1L; last = seq 3L } }
          recent = []
          catalog = emptyCatalog
          basedOn = seq 3L
          frameDigest = Digest "frame" }

    let rendered =
        Assemble.systemParts prompt |> List.map ContentPart.render |> String.concat "\n"

    Expect.isFalse
        (rendered.Contains("recall", System.StringComparison.OrdinalIgnoreCase))
        "Core projects typed coordinates and handles without depending on an App tool name"

    Expect.stringContains rendered reference.blob.hash "the exact content address remains visible"
    Expect.stringContains rendered "1..3" "the exact omitted semantic range remains visible"

let tests =
    testList
        "Galatea.Core.UnitTests"
        [ testList
              "unit"
              [ testCase "an input makes a model step due" ``an input makes a model step due``
                testCase
                    "a call-free reply rests when a model step is due"
                    ``a call-free reply rests when a model step is due``
                testCase
                    "a reply is absorbed when no model step is due"
                    ``a reply is absorbed when no model step is due``
                testCase
                    "calls in one reply execute serially in reply order"
                    ``calls in one reply execute serially in reply order``
                testCase "an out-of-order tool outcome is absorbed" ``an out-of-order tool outcome is absorbed``
                testCase
                    "input cannot interleave an open tool continuation"
                    ``input cannot interleave an open tool continuation``
                testCase
                    "assemble returns Overflow when mandatory frame cannot fit"
                    ``assemble returns Overflow when mandatory frame cannot fit``
                testCase
                    "assemble trims only whole old groups and marks elision"
                    ``assemble trims only whole old groups and marks elision``
                testCase
                    "assemble can elide an older input while a model step remains due"
                    ``assemble can elide an older input while a model step remains due``
                testCase
                    "assemble can elide older groups during a long tool cadence"
                    ``assemble can elide older groups during a long tool cadence``
                testCase
                    "the frame charge includes empty message structure"
                    ``the frame charge includes empty message structure``
                testCase
                    "assemble keeps a tool call and outcome in one closed window"
                    ``assemble keeps a tool call and outcome in one closed window``
                testCase
                    "assemble never cuts a reply from its tool outcomes"
                    ``assemble never cuts a reply from its tool outcomes``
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
                    ``artifact absence and an explicitly empty artifact have distinct frame digests``
                testCase
                    "core content and elision projections do not name an App retrieval tool"
                    ``core content and elision projections do not name an App retrieval tool`` ] ]
