module Galatea.Core.UnitTests

open Expecto
open Galatea.Core

let private seq n = SemanticSeq n
let private principal n = Principal n

let private accepted state event =
    Decide.decide state event
    |> Option.defaultWith (fun () -> failtestf "expected %A to be admissible in %A" event state)

let private contract name =
    { name = ToolName name
      contractDigest = Digest("contract:" + name) }

let private call name =
    ReplyPart.ToolCall(contract name, ToolArgs "{}")

let private input _ text =
    Input(principal "person", [ Text text ])

let private reply _ parts = Reply parts

let private returned text = ToolOutcome.returned [ Text text ]

let private prepare budget genesis standing catalog events =
    events
    |> Assemble.HistoryWindow.ofEvents budget
    |> Assemble.prepareWindow genesis standing catalog

let private toolCall sequence index name =
    { id = ToolCallId(seq sequence, index)
      contract = contract name
      args = ToolArgs "{}" }

let ``an input makes a model step due`` () =
    let state = accepted State.initial (input "one" "hello")
    Expect.equal state.head (seq 1L) "the semantic head advances"
    Expect.isTrue (Decide.due state) "the model owes a reply"
    Expect.isNone (Decide.nextToolCall state) "input does not dispatch a tool"

let ``a call-free reply rests when a model step is due`` () =
    let state1 = accepted State.initial (input "one" "hello")
    let state2 = accepted state1 (reply 1L [ ReplyPart.Content(Text "done") ])

    Expect.equal state2.head (seq 2L) "the reply commits next"
    Expect.isFalse (Decide.due state2) "the reply settled the exact semantic head"
    Expect.isNone (Decide.nextToolCall state2) "speaking is not a tool call"

let ``a reply is rejected when no model step is due`` () =
    Expect.isNone
        (Decide.decide State.initial (reply 0L [ ReplyPart.Content(Text "unsolicited") ]))
        "an unsolicited reply cannot enter semantic history"

let ``calls in one reply execute serially in reply order`` () =
    let state1 = accepted State.initial (input "one" "go")

    let state2 =
        accepted state1 (reply 1L [ call "first"; call "second"; call "third" ])

    Expect.equal (Decide.nextToolCall state2) (Some(toolCall 2L 0 "first")) "only the first call is dispatched"

    let state3 = accepted state2 (ToolResolved(ToolCallId(seq 2L, 0), returned "one"))

    Expect.equal
        (Decide.nextToolCall state3)
        (Some(toolCall 2L 1 "second"))
        "the second call starts only after the first is terminal"

    let state4 =
        accepted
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
        (Decide.nextToolCall state4)
        (Some(toolCall 2L 2 "third"))
        "uncertainty does not cancel later unconditional calls"

    let state5 =
        accepted
            state4
            (ToolResolved(
                ToolCallId(seq 2L, 2),
                Refused
                    { code = "denied"
                      detail = "not authorized" }
            ))

    Expect.isNone (Decide.nextToolCall state5) "the batch is complete"
    Expect.isTrue (Decide.due state5) "terminal results make the next model step due"

let ``reply projection and scheduling share derived tool call ids`` () =
    let replySequence = seq 7L

    let parts =
        [ ReplyPart.Content(Text "before")
          call "first"
          ReplyPart.Content(Text "between")
          call "second" ]

    let projectedIds =
        ReplyPart.project replySequence parts
        |> List.choose (function
            | MessagePart.ToolCall call -> Some call.id
            | MessagePart.Content _
            | MessagePart.ToolResult _ -> None)

    let scheduledIds = ReplyPart.calls replySequence parts |> List.map _.id

    Expect.equal
        projectedIds
        scheduledIds
        "one canonical derivation assigns call coordinates to both the prompt and scheduler"

let ``an out-of-order tool outcome is rejected`` () =
    let state1 = accepted State.initial (input "one" "go")
    let state2 = accepted state1 (reply 1L [ call "first"; call "second" ])

    Expect.isNone
        (Decide.decide state2 (ToolResolved(ToolCallId(seq 2L, 1), returned "too early")))
        "no later call can skip the open head call"

let ``input cannot interleave an open tool continuation`` () =
    let state1 = accepted State.initial (input "one" "go")
    let state2 = accepted state1 (reply 1L [ call "first" ])

    Expect.isNone
        (Decide.decide state2 (input "too-early" "must remain outside semantic history"))
        "the open semantic cycle retains exclusive admission"

let ``semantic principal identifiers are non-empty and bounded`` () =
    let oversized = Principal(String.replicate (Principal.maxUtf8Bytes + 1) "p")
    let utf8Boundary = Principal(String.replicate 85 "界")
    let utf8Overflow = Principal(String.replicate 86 "界")

    Expect.isNone
        (Decide.decide State.initial (Input(Principal "", [ Text "empty" ])))
        "an empty attribution identifier is not semantic input"

    Expect.isNone
        (Decide.decide State.initial (Input(oversized, [ Text "too long" ])))
        "unbounded identity text cannot invalidate the standing-frame reserve"

    Expect.isSome
        (Decide.decide State.initial (Input(Principal(String.replicate Principal.maxUtf8Bytes "p"), [ Text "bounded" ])))
        "the documented maximum remains admissible"

    Expect.isSome
        (Decide.decide State.initial (Input(Principal " ", [ Text "opaque identifier" ])))
        "Core bounds an opaque identifier rather than imposing display-name policy"

    Expect.isSome
        (Decide.decide State.initial (Input(utf8Boundary, [ Text "within 256 UTF-8 bytes" ])))
        "a principal at the UTF-8 byte boundary is valid"

    Expect.isNone
        (Decide.decide State.initial (Input(utf8Overflow, [ Text "over 256 UTF-8 bytes" ])))
        "a principal beyond the UTF-8 byte boundary is invalid"

let ``canonical fields prefix UTF-8 byte lengths`` () =
    Expect.equal (Canonical.fields [ "A" ]) "1:A" "ASCII occupies one UTF-8 byte"
    Expect.equal (Canonical.fields [ "界" ]) "3:界" "a non-ASCII field is prefixed by its UTF-8 byte length"
    Expect.equal (Canonical.fields [ "😀" ]) "4:😀" "a supplementary scalar occupies four UTF-8 bytes"

let ``frame text measure uses UTF-8 bytes`` () =
    let ascii = Assemble.partsMeasure [ Text "A" ]
    let cjk = Assemble.partsMeasure [ Text "界" ]
    let emoji = Assemble.partsMeasure [ Text "😀" ]

    Expect.equal (cjk - ascii) 2L "the measure reflects the two additional UTF-8 bytes"
    Expect.equal (emoji - ascii) 3L "the measure reflects the three additional UTF-8 bytes"

let ``semantic sequence exhaustion fails stop instead of wrapping`` () =
    let exhausted =
        { head = SemanticSeq System.Int64.MaxValue
          phase = Rest }

    Expect.isNone
        (Decide.decide exhausted (input "next" "must not wrap"))
        "the append boundary cannot produce a negative semantic coordinate"

    Expect.isNone
        (Decide.decide
            { exhausted with
                head = SemanticSeq -1L }
            (input "invalid" "must not advance"))
        "a corrupt negative coordinate is not a valid transition source"

    let penultimateRest =
        { head = SemanticSeq(System.Int64.MaxValue - 1L)
          phase = Rest }

    Expect.isNone
        (Decide.decide penultimateRest (input "too-late" "would leave an unanswerable input"))
        "input admission reserves one sequence for its minimum reply"

    let penultimateDue =
        { penultimateRest with
            phase = ModelDue }

    Expect.isSome
        (Decide.decide penultimateDue (Reply [ ReplyPart.Content(Text "final") ]))
        "a call-free final reply can close at the maximum sequence"

    Expect.isNone
        (Decide.decide penultimateDue (Reply [ call "no-room-for-result" ]))
        "a tool-bearing reply reserves its outcomes and a minimum follow-up reply"

    let fourSlotsDue =
        { head = SemanticSeq(System.Int64.MaxValue - 4L)
          phase = ModelDue }

    let firstToolDue =
        accepted fourSlotsDue (Reply [ call "penultimate-tool"; call "last-tool" ])

    let lastToolDue =
        accepted firstToolDue (ToolResolved(ToolCallId(seq (System.Int64.MaxValue - 3L), 0), returned "first done"))

    let followupDue =
        accepted lastToolDue (ToolResolved(ToolCallId(seq (System.Int64.MaxValue - 3L), 1), returned "second done"))

    Expect.isSome
        (Decide.decide followupDue (Reply [ ReplyPart.Content(Text "closed") ]))
        "the reserved slots close the tool continuation without overflow"

let private emptyCatalog =
    { revision = CatalogRevision "empty"
      tools = [] }

let private genesis constitution = { constitution = constitution }
let private standing pinned = StandingMaterial pinned

let ``assemble returns Overflow when mandatory frame cannot fit`` () =
    match Assemble.assemble { units = 3 } (genesis [ Text "required" ]) (standing []) emptyCatalog [] with
    | Overflow overflow ->
        Expect.isGreaterThan overflow.requiredUnits overflow.budgetUnits "the exact overage is reported"
    | Fit _ -> failtest "an unschedulable standing frame must not be silently trimmed"

let ``mandatory overflow does not inspect semantic history`` () =
    let invalidHistory = [ Input(principal "person", [ Text null ]) ]
    let budget = { units = 0 }
    let requiredGenesis = genesis [ Text "required" ]

    match Assemble.draft budget requiredGenesis (standing []) emptyCatalog invalidHistory with
    | Error overflow ->
        Expect.equal overflow.budgetUnits 0 "the caller's clamped budget is preserved"
        Expect.isGreaterThan overflow.requiredUnits 0 "mandatory material alone explains the overflow"
    | Ok _ -> failtest "mandatory material cannot fit in a zero-character frame"

let ``frame measure overflow remains greater than every legal budget`` () =
    let image =
        Image
            { hash = String.replicate 64 "a"
              mediaType = "image/jpeg"
              byteLength = 300_000_000L }

    let events = [ Input(principal "large", [ image; image ]) ]

    match Assemble.assemble { units = System.Int32.MaxValue } (genesis []) (standing []) emptyCatalog events with
    | Overflow _ -> ()
    | Fit _ -> failtest "a mathematical measure above Int32.MaxValue cannot collapse onto a legal budget"

let ``draft finalization is exactly the assembled frame`` () =
    let budget = { units = 1000 }

    let events =
        [ input "one" (String.replicate 5000 "x")
          reply 1L [ ReplyPart.Content(Text "old answer") ]
          input "two" "new"
          reply 3L [ ReplyPart.Content(Text "answer") ] ]

    match
        Assemble.draft budget (genesis []) (standing []) emptyCatalog events,
        Assemble.assemble budget (genesis []) (standing []) emptyCatalog events
    with
    | Ok draft, Fit prompt ->
        Expect.equal
            (Assemble.finalize draft)
            prompt
            "finalization adds lineage to the exact projection selected by draft fitting"
    | Error overflow, Overflow assembledOverflow ->
        failtestf "the reference frame should fit, but both paths overflowed: %A / %A" overflow assembledOverflow
    | draftResult, assembly -> failtestf "draft and assembly disagreed: %A / %A" draftResult assembly

let ``assemble trims only whole old groups and marks elision`` () =
    let events =
        [ input "one" (String.replicate 5000 "x")
          reply 1L [ ReplyPart.Content(Text "old answer") ]
          input "two" "new"
          reply 3L [ ReplyPart.Content(Text "answer") ] ]

    match Assemble.assemble { units = 1000 } (genesis []) (standing []) emptyCatalog events with
    | Overflow _ -> failtest "the bounded tail should fit"
    | Fit prompt ->
        Expect.equal prompt.basedOn (seq 4L) "the view records the highest semantic sequence included"
        Expect.isLessThanOrEqual (Assemble.frameMeasure prompt) 1000 "the complete prompt fits its budget"

        Expect.equal
            prompt.elision
            (Some { first = seq 1L; last = seq 1L })
            "the cut names the exact omitted semantic prefix"

        Expect.isFalse
            (prompt.recent |> List.exists (fun message -> message.source.IsNone))
            "projection metadata must not masquerade as a semantic user message"

let ``assemble can elide an older input while a model step remains due`` () =
    let events =
        [ input "first" (String.replicate 5000 "x"); input "continuation" "continue" ]

    match Assemble.assemble { units = 1000 } (genesis []) (standing []) emptyCatalog events with
    | Overflow _ -> failtest "the latest independent input should fit"
    | Fit prompt ->
        Expect.equal
            prompt.elision
            (Some { first = seq 1L; last = seq 1L })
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

    match Assemble.assemble { units = 1000 } (genesis []) (standing []) emptyCatalog events with
    | Overflow _ -> failtest "the latest closed reply and tool outcome should fit"
    | Fit prompt ->
        Expect.equal
            prompt.elision
            (Some { first = seq 1L; last = seq 3L })
            "older append-order groups are elided without waiting for Rest"

        Expect.equal
            (prompt.recent |> List.choose _.source)
            [ seq 4L; seq 5L; seq 6L ]
            "the reply and its ordered outcomes remain one semantic group"

let ``the frame measure includes empty message structure`` () =
    let emptyMessage =
        { source = Some(seq 1L)
          role = Agent
          content = []
          artifact = None }

    Expect.isGreaterThan (Assemble.messageMeasure emptyMessage) 0 "an attributed role and source are not free"

let ``assemble keeps a tool call and outcome in one closed window`` () =
    let callId = ToolCallId(seq 4L, 0)

    let events =
        [ input "old" (String.replicate 5000 "x")
          reply 1L [ ReplyPart.Content(Text "old answer") ]
          input "go" "go"
          reply 3L [ call "first" ]
          ToolResolved(callId, returned "done") ]

    match Assemble.assemble { units = 1000 } (genesis []) (standing []) emptyCatalog events with
    | Overflow _ -> failtest "the closed recent interaction should fit"
    | Fit prompt ->
        let parts = prompt.recent |> List.collect _.content

        Expect.isTrue
            (parts
             |> List.exists (function
                 | MessagePart.ToolCall call -> call.id = callId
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
        match Assemble.assemble { units = budget } (genesis []) (standing []) emptyCatalog events with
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
        match Assemble.assemble { units = 1000 } (genesis []) (standing []) emptyCatalog events with
        | Overflow _ -> failtest "the elision marker and closed tool window should fit"
        | Fit prompt -> Assemble.frameMeasure prompt

    match Assemble.assemble { units = int required - 1 } (genesis []) (standing []) emptyCatalog events with
    | Fit _ -> failtest "the complete closed tool window cannot fit"
    | Overflow overflow ->
        Expect.equal overflow.requiredUnits required "requiredUnits includes both the call and its outcome"

let ``overflow reports the exact requirement when the only semantic group cannot be elided`` () =
    let events = [ input "only" (String.replicate 5000 "x") ]

    let required =
        match Assemble.assemble { units = 10000 } (genesis []) (standing []) emptyCatalog events with
        | Overflow overflow -> failtestf "the reference budget should fit the one semantic group: %A" overflow
        | Fit prompt -> Assemble.frameMeasure prompt

    match Assemble.assemble { units = int required - 1 } (genesis []) (standing []) emptyCatalog events with
    | Fit _ -> failtest "the only semantic group cannot be elided"
    | Overflow overflow ->
        Expect.equal
            overflow.requiredUnits
            required
            "the error reports the real closed-frame requirement rather than a sentinel"

let ``artifact-aware fit preserves a reply group across the append boundary`` () =
    let callId = ToolCallId(seq 2L, 0)

    let history = [ input "old" (String.replicate 5000 "x"); reply 1L [ call "work" ] ]

    let extra = [ ToolResolved(callId, returned "done") ]

    let selected =
        Assemble.draft { units = 1000 } (genesis []) (standing []) emptyCatalog (history @ extra)
        |> Result.defaultWith (fun overflow -> failtestf "the closed reply group should fit: %A" overflow)
        |> Assemble.finalize

    Expect.equal selected.elision (Some { first = seq 1L; last = seq 1L }) "only the old input is omitted"

    Expect.equal
        (selected.recent |> List.choose _.source)
        [ seq 2L; seq 3L ]
        "the reply and newly appended result remain indivisible"

    let exactBudget = { units = int (Assemble.frameMeasure selected) }

    let projection =
        prepare exactBudget (genesis []) (standing []) emptyCatalog history
        |> Result.defaultWith (fun overflow -> failtestf "the base projection should fit: %A" overflow)

    Expect.isTrue
        (Assemble.fitsAppendedWithArtifacts exactBudget Assemble.ArtifactWindow.empty projection extra)
        "the exact closed-frame boundary fits"

    Expect.isFalse
        (Assemble.fitsAppendedWithArtifacts
            { units = exactBudget.units - 1 }
            Assemble.ArtifactWindow.empty
            projection
            extra)
        "one measure unit below the closed-frame boundary overflows"

let ``artifact-aware fit is exact across decimal length boundaries`` () =
    let projection =
        prepare { units = System.Int32.MaxValue } (genesis []) (standing []) emptyCatalog []
        |> Result.defaultWith (fun overflow -> failtestf "the empty base projection should fit: %A" overflow)

    for size in [ 0; 8; 9; 10; 98; 99; 100; 998; 999; 1000 ] do
        let extra = [ input "candidate" (String.replicate size "x") ]

        let exactBudget =
            Assemble.draft { units = System.Int32.MaxValue } (genesis []) (standing []) emptyCatalog extra
            |> Result.defaultWith (fun overflow -> failtestf "the reference frame should fit: %A" overflow)
            |> Assemble.finalize
            |> Assemble.frameMeasure
            |> fun units -> { units = int units }

        Expect.isTrue
            (Assemble.fitsAppendedWithArtifacts exactBudget Assemble.ArtifactWindow.empty projection extra)
            (sprintf "the exact frame fits for payload length %d" size)

        Expect.isFalse
            (Assemble.fitsAppendedWithArtifacts
                { units = exactBudget.units - 1 }
                Assemble.ArtifactWindow.empty
                projection
                extra)
            (sprintf "one measure unit less overflows for payload length %d" size)

let ``artifact-aware fit agrees at budget and semantic-coordinate boundaries`` () =
    let replyResultSplit replySequence =
        let history =
            [ for index in 1 .. int replySequence - 1 do
                  input (string index) ("input-" + string index) ]
            @ [ reply replySequence [ call "work" ] ]

        history, [ ToolResolved(ToolCallId(seq replySequence, 0), returned (sprintf "result-after-%d" replySequence)) ]

    let malformed = ToolResolved(ToolCallId(seq 1L, 0), returned "orphan")

    let scenarios =
        [ [], []
          [], [ input "one" "candidate" ]
          [ malformed ], []
          replyResultSplit 9L
          replyResultSplit 10L
          replyResultSplit 99L
          replyResultSplit 100L ]

    for history, extra in scenarios do
        let allEvents = history @ extra

        let referenceMeasure =
            Assemble.draft { units = System.Int32.MaxValue } (genesis []) (standing []) emptyCatalog allEvents
            |> Result.defaultWith (fun overflow -> failtestf "the maximum budget should fit: %A" overflow)
            |> Assemble.finalize
            |> Assemble.frameMeasure

        let projection =
            prepare { units = System.Int32.MaxValue } (genesis []) (standing []) emptyCatalog history
            |> Result.defaultWith (fun overflow -> failtestf "the base projection should fit: %A" overflow)

        for units in
            [ -1
              0
              max 0 (int referenceMeasure - 1)
              int referenceMeasure
              System.Int32.MaxValue ]
            |> List.distinct do
            let budget = { units = units }

            let expected =
                Assemble.draft budget (genesis []) (standing []) emptyCatalog allEvents
                |> Result.isOk

            let actual =
                Assemble.fitsAppendedWithArtifacts budget Assemble.ArtifactWindow.empty projection extra

            Expect.equal
                actual
                expected
                (sprintf
                    "artifact-aware admission matches canonical drafting at budget %d with %d base and %d appended events"
                    units
                    history.Length
                    extra.Length)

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

let ``non-image uncertainty evidence is measured as its bounded model projection`` () =
    let evidence =
        { hash = String.replicate 64 "a"
          mediaType = "text/plain"
          byteLength = System.Int64.MaxValue }

    let message =
        { source = Some(seq 1L)
          role = Tool
          content =
            [ MessagePart.ToolResult(
                  ToolCallId(seq 1L, 0),
                  Uncertain
                      { stage = ResponseReceived
                        code = "lost"
                        detail = "the response was lost"
                        evidence = Some evidence }
              ) ]
          artifact = None }

    Expect.isLessThan
        (Assemble.messageMeasure message)
        10000
        "a non-image evidence blob is rendered as an exact bounded handle, not embedded bytes"

let ``frame digest depends on the model projection of a tool outcome`` () =
    let digest outcome =
        let callId = ToolCallId(seq 2L, 0)

        let events =
            [ input "one" "go"; reply 1L [ call "work" ]; ToolResolved(callId, outcome) ]

        match Assemble.assemble { units = 10000 } (genesis []) (standing []) emptyCatalog events with
        | Fit prompt -> prompt.frameDigest
        | Overflow overflow -> failtestf "the bounded prompt should fit: %A" overflow

    let codeAbsent =
        Refused
            { code = ""
              detail = "same visible refusal" }

    let detailAbsent =
        Refused
            { code = "same visible refusal"
              detail = "" }

    Expect.equal
        (ToolOutcome.project codeAbsent)
        (ToolOutcome.project detailAbsent)
        "the two semantic outcomes have the same model-visible projection"

    Expect.equal
        (digest codeAbsent)
        (digest detailAbsent)
        "provider lineage is bound to the projected model view rather than a second outcome encoding"

let ``artifact-aware drafting elides older groups before declaring overflow`` () =
    let budget = { units = 10000 }

    let events =
        [ input "one" "old question"
          reply 1L [ ReplyPart.Content(Text "old answer") ]
          input "two" "new question"
          reply 3L [ ReplyPart.Content(Text "new answer") ] ]

    let projection =
        prepare budget (genesis []) (standing []) emptyCatalog events
        |> Result.defaultWith (fun overflow -> failtestf "the semantic projection should fit: %A" overflow)

    let finalized artifacts =
        Assemble.draftPreparedWithArtifacts budget (Assemble.ArtifactWindow.ofMap artifacts) projection
        |> Result.defaultWith (fun overflow -> failtestf "the artifact-aware frame should fit: %A" overflow)
        |> Assemble.finalize

    let withoutArtifact = finalized Map.empty
    let withEmptyArtifact = finalized (Map.ofList [ seq 4L, "" ])
    let withArtifact = finalized (Map.ofList [ seq 4L, "native-continuation" ])

    Expect.notEqual withArtifact.frameDigest withoutArtifact.frameDigest "the digest binds the exact provider view"

    Expect.notEqual
        withEmptyArtifact.frameDigest
        withoutArtifact.frameDigest
        "an explicitly present empty artifact differs from absence"

    Expect.equal
        (withArtifact.recent
         |> List.map (fun message -> message.source, message.role, message.content))
        (withoutArtifact.recent
         |> List.map (fun message -> message.source, message.role, message.content))
        "provider metadata does not alter semantic projection"

    let mandatoryCharge =
        Assemble.draft budget (genesis []) (standing []) emptyCatalog []
        |> Result.defaultWith (fun overflow -> failtestf "mandatory material should fit: %A" overflow)
        |> Assemble.finalize
        |> Assemble.frameMeasure

    let artifacts =
        Map.ofList [ seq 2L, String.replicate 2000 "x"; seq 4L, "new-continuation" ]

    let minimumClosed =
        match
            Assemble.draftPreparedWithArtifacts
                { units = int mandatoryCharge }
                (Assemble.ArtifactWindow.ofMap artifacts)
                projection
        with
        | Ok _ -> failtest "the mandatory-only budget cannot contain the newest semantic group"
        | Error overflow -> overflow.requiredUnits

    let frame =
        Assemble.draftPreparedWithArtifacts
            { units = int minimumClosed }
            (Assemble.ArtifactWindow.ofMap artifacts)
            projection
        |> Result.defaultWith (fun overflow -> failtestf "the newest complete group should fit: %A" overflow)
        |> Assemble.finalize

    Expect.equal
        (frame.recent |> List.map _.source)
        [ Some(seq 4L) ]
        "an older artifact is elided with its semantic group"

    Expect.equal frame.recent.Head.artifact (Some "new-continuation") "the newest required continuation remains exact"

    let boundedWindow =
        Assemble.ArtifactWindow.ofMap (Map.ofList [ seq 4L, "new-continuation" ])
        |> Assemble.ArtifactWindow.withCutoff (seq 2L) 2000L

    let boundedFrame =
        Assemble.draftPreparedWithArtifacts { units = int minimumClosed } boundedWindow projection
        |> Result.defaultWith (fun overflow -> failtestf "the metadata-only artifact boundary should fit: %A" overflow)
        |> Assemble.finalize

    Expect.equal
        boundedFrame
        frame
        "an unmaterialized artifact boundary is measured exactly and cannot re-enter as an artifact-free group"

    let oldProjection =
        prepare budget (genesis []) (standing []) emptyCatalog (events |> List.take 2)
        |> Result.defaultWith (fun overflow -> failtestf "the old semantic projection should fit: %A" overflow)

    let oldArtifact = String.replicate 2000 "x"

    let materializedOverflow =
        Assemble.draftPreparedWithArtifacts
            { units = int mandatoryCharge }
            (Assemble.ArtifactWindow.ofMap (Map.ofList [ seq 2L, oldArtifact ]))
            oldProjection

    let boundedOverflow =
        Assemble.draftPreparedWithArtifacts
            { units = int mandatoryCharge }
            (Assemble.ArtifactWindow.empty
             |> Assemble.ArtifactWindow.withCutoff (seq 2L) 2000L)
            oldProjection

    Expect.equal
        boundedOverflow
        materializedOverflow
        "a newest unmaterialized artifact reports the same exact overflow as its materialized payload"

let ``core content and elision projections do not name an App retrieval tool`` () =
    let reference =
        { blob =
            { hash = String.replicate 64 "a"
              mediaType = "text/plain"
              byteLength = 12L }
          preview = "preview" }

    let prompt =
        { system = [ Referenced reference ]
          elision = Some { first = seq 1L; last = seq 3L }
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

let ``standing material is attributed to the App without inventing model authorship`` () =
    let rendered =
        Assemble.frameSystem (genesis []) (standing [ Text "owner seed or committed memory" ])
        |> List.map ContentPart.render
        |> String.concat ""

    Expect.stringContains rendered "App-supplied" "the frame identifies the boundary that furnished standing material"

    Expect.isFalse
        (rendered.Contains("model-authored", System.StringComparison.Ordinal))
        "opaque standing material cannot claim one author for mixed provenance"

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
                    "a reply is rejected when no model step is due"
                    ``a reply is rejected when no model step is due``
                testCase
                    "calls in one reply execute serially in reply order"
                    ``calls in one reply execute serially in reply order``
                testCase
                    "reply projection and scheduling share derived tool call ids"
                    ``reply projection and scheduling share derived tool call ids``
                testCase "an out-of-order tool outcome is rejected" ``an out-of-order tool outcome is rejected``
                testCase
                    "input cannot interleave an open tool continuation"
                    ``input cannot interleave an open tool continuation``
                testCase
                    "semantic principal identifiers are non-empty and bounded"
                    ``semantic principal identifiers are non-empty and bounded``
                testCase "canonical fields prefix UTF-8 byte lengths" ``canonical fields prefix UTF-8 byte lengths``
                testCase "frame text measure uses UTF-8 bytes" ``frame text measure uses UTF-8 bytes``
                testCase
                    "semantic sequence exhaustion fails stop instead of wrapping"
                    ``semantic sequence exhaustion fails stop instead of wrapping``
                testCase
                    "assemble returns Overflow when mandatory frame cannot fit"
                    ``assemble returns Overflow when mandatory frame cannot fit``
                testCase
                    "mandatory overflow does not inspect semantic history"
                    ``mandatory overflow does not inspect semantic history``
                testCase
                    "frame measure overflow remains greater than every legal budget"
                    ``frame measure overflow remains greater than every legal budget``
                testCase
                    "draft finalization is exactly the assembled frame"
                    ``draft finalization is exactly the assembled frame``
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
                    "the frame measure includes empty message structure"
                    ``the frame measure includes empty message structure``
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
                    "overflow reports the exact requirement when the only semantic group cannot be elided"
                    ``overflow reports the exact requirement when the only semantic group cannot be elided``
                testCase
                    "artifact-aware fit preserves a reply group across the append boundary"
                    ``artifact-aware fit preserves a reply group across the append boundary``
                testCase
                    "artifact-aware fit is exact across decimal length boundaries"
                    ``artifact-aware fit is exact across decimal length boundaries``
                testCase
                    "artifact-aware fit agrees at budget and semantic-coordinate boundaries"
                    ``artifact-aware fit agrees at budget and semantic-coordinate boundaries``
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
                    "non-image uncertainty evidence is measured as its bounded model projection"
                    ``non-image uncertainty evidence is measured as its bounded model projection``
                testCase
                    "frame digest depends on the model projection of a tool outcome"
                    ``frame digest depends on the model projection of a tool outcome``
                testCase
                    "artifact-aware drafting elides older groups before declaring overflow"
                    ``artifact-aware drafting elides older groups before declaring overflow``
                testCase
                    "core content and elision projections do not name an App retrieval tool"
                    ``core content and elision projections do not name an App retrieval tool``
                testCase
                    "standing material is attributed to the App without inventing model authorship"
                    ``standing material is attributed to the App without inventing model authorship`` ] ]
