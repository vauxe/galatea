module Galatea.Core.PropertyTests

open Expecto
open FsCheck
open Galatea.TestSupport
open Galatea.Core

let private fitContract name =
    { name = ToolName name
      contractDigest = Digest("contract:" + name) }

let private fitCall name =
    ReplyPart.ToolCall(fitContract name, ToolArgs "{}")

let private fitInput text =
    Input(Principal "person", [ Text text ])

let private fitReply text = Reply [ ReplyPart.Content(Text text) ]

let private fitResult replySequence callIndex text =
    ToolResolved(ToolCallId(SemanticSeq replySequence, callIndex), ToolOutcome.returned [ Text text ])

let private candidateHistories oldText newText =
    [ [ fitInput oldText; fitReply "old reply" ], [ fitInput newText ]
      [ fitInput oldText ], [ fitReply newText ]
      [ fitInput "go"; Reply [ fitCall "work" ] ], [ fitResult 2L 0 newText ]
      [ fitInput "go"
        Reply [ fitCall "first"; fitCall "second" ]
        fitResult 2L 0 oldText ],
      [ fitResult 2L 1 newText ]
      [ fitInput "go"; Reply [ fitCall "work" ]; fitResult 2L 0 oldText ], [ fitReply newText ] ]

let private emptyCatalog =
    { revision = CatalogRevision "empty"
      tools = [] }

let private emptyGenesis = { constitution = [] }
let private emptyStanding = StandingMaterial []

let private prepare budget genesis standing catalog events =
    events
    |> Assemble.HistoryWindow.ofEvents budget
    |> Assemble.prepareWindow genesis standing catalog

let tests =
    testList
        "Galatea.Core.PropertyTests"
        [ testList
              "unit"
              [ testPropertyWithConfig fsConfig "decide is total" (fun (state: State) (event: Event) ->
                    Decide.decide state event |> ignore
                    true)

                testPropertyWithConfig
                    fsConfig
                    "an accepted decision advances exactly one semantic sequence"
                    (fun (state: State) (event: Event) ->
                        match Decide.decide state event with
                        | None -> true
                        | Some accepted ->
                            let (SemanticSeq before) = state.head
                            accepted.head = SemanticSeq(before + 1L))

                testPropertyWithConfig fsConfig "only ToolsDue projects a tool call" (fun (state: State) ->
                    match state.phase, Decide.nextToolCall state with
                    | ToolsDue _, Some _ -> true
                    | (Rest | ModelDue), None -> true
                    | _ -> false)

                testPropertyWithConfig
                    fsConfig
                    "every fitted prompt respects its complete budget"
                    (fun (PositiveInt codeUnits) (events: Event list) ->
                        match
                            Assemble.assemble { codeUnits = codeUnits } emptyGenesis emptyStanding emptyCatalog events
                        with
                        | Fit prompt -> Assemble.frameCharge prompt <= int64 codeUnits
                        | Overflow _ -> true)

                testPropertyWithConfig
                    fsConfig
                    "bounded history assembly is identical to full-history assembly"
                    (fun (NonNegativeInt budgetSeed) (events: Event list) ->
                        let budget = { codeUnits = budgetSeed % 6000 }

                        let window = Assemble.HistoryWindow.ofEvents budget events

                        Assemble.assembleWindow emptyGenesis emptyStanding emptyCatalog window = Assemble.assemble
                            budget
                            emptyGenesis
                            emptyStanding
                            emptyCatalog
                            events)

                testPropertyWithConfig
                    fsConfig
                    "incremental bounded history is identical to one-pass construction"
                    (fun (NonNegativeInt budgetSeed) (events: Event list) ->
                        let budget = { codeUnits = budgetSeed % 6000 }

                        let incremental =
                            (Assemble.HistoryWindow.empty budget, events)
                            ||> List.fold (fun window event -> Assemble.HistoryWindow.append event window)

                        let onePass = Assemble.HistoryWindow.ofEvents budget events

                        let incrementalFrame =
                            Assemble.assembleWindow emptyGenesis emptyStanding emptyCatalog incremental

                        let onePassFrame =
                            Assemble.assembleWindow emptyGenesis emptyStanding emptyCatalog onePass

                        incrementalFrame = onePassFrame)

                testCase "bounded history discards a prefix that can never re-enter a frame" (fun () ->
                    let budget = { codeUnits = 1000 }

                    let events =
                        List.init 10_000 (fun index -> fitInput (sprintf "%05d-%s" index (String.replicate 1000 "x")))

                    let window = Assemble.HistoryWindow.ofEvents budget events

                    Expect.equal
                        (Assemble.HistoryWindow.retainedEventCount window)
                        1
                        "only the newest oversized indivisible group remains"

                    match Assemble.assembleWindow emptyGenesis emptyStanding emptyCatalog window with
                    | Fit _ -> failtest "the newest oversized group must still report its honest overflow"
                    | Overflow overflow ->
                        Expect.isGreaterThan
                            overflow.requiredCodeUnits
                            overflow.budgetCodeUnits
                            "discarding the unreachable prefix cannot hide the newest-group overflow")

                testPropertyWithConfig
                    fsConfig
                    "prepared fit agrees with drafting the appended semantic history"
                    (fun (NonNegativeInt budgetSeed) (NonNegativeInt oldSizeSeed) (NonNegativeInt newSizeSeed) ->
                        let budget = { codeUnits = budgetSeed % 6000 }
                        let oldText = String.replicate (oldSizeSeed % 1000) "o"
                        let newText = String.replicate (newSizeSeed % 1000) "n"

                        let genesis = { constitution = [ Text "constitution" ] }
                        let standing = StandingMaterial [ Text "pinned" ]

                        candidateHistories oldText newText
                        |> List.forall (fun (history, extra) ->
                            let actual =
                                match prepare budget genesis standing emptyCatalog history with
                                | Error _ -> false
                                | Ok projection ->
                                    Assemble.fitsAppendedWithArtifacts
                                        budget
                                        Assemble.ArtifactWindow.empty
                                        projection
                                        extra

                            let expected =
                                Assemble.draft budget genesis standing emptyCatalog (history @ extra)
                                |> Result.isOk

                            actual = expected))

                testPropertyWithConfig
                    fsConfig
                    "prepared fit agrees across every generated append boundary"
                    (fun (NonNegativeInt budgetSeed) (NonNegativeInt splitSeed) (events: Event list) ->
                        let budget = { codeUnits = budgetSeed % 6000 }
                        let splitIndex = splitSeed % (events.Length + 1)
                        let history, extra = List.splitAt splitIndex events

                        let actual =
                            match prepare budget emptyGenesis emptyStanding emptyCatalog history with
                            | Error _ -> false
                            | Ok projection ->
                                Assemble.fitsAppendedWithArtifacts
                                    budget
                                    Assemble.ArtifactWindow.empty
                                    projection
                                    extra

                        actual = (Assemble.draft budget emptyGenesis emptyStanding emptyCatalog events
                                  |> Result.isOk))

                testPropertyWithConfig
                    fsConfig
                    "a length-only artifact cutoff is equivalent to its materialized payload"
                    (fun (NonNegativeInt cutoffSizeSeed) (NonNegativeInt newestSizeSeed) ->
                        let cutoffArtifact = String.replicate (cutoffSizeSeed % 1000) "c"
                        let newestArtifact = String.replicate (newestSizeSeed % 1000) "n"

                        let events =
                            [ fitInput "go"
                              Reply [ fitCall "work" ]
                              fitResult 2L 0 "done"
                              fitInput "again"
                              fitReply "new reply" ]

                        let projection =
                            prepare { codeUnits = 10000 } emptyGenesis emptyStanding emptyCatalog events
                            |> Result.defaultWith (fun overflow -> failtestf "projection should fit: %A" overflow)

                        let chargedLength (value: string) = max 1 value.Length

                        let shrunkBudget =
                            { codeUnits = chargedLength cutoffArtifact + chargedLength newestArtifact - 1 }

                        let materialized =
                            Map.ofList [ SemanticSeq 2L, cutoffArtifact; SemanticSeq 5L, newestArtifact ]
                            |> Assemble.ArtifactWindow.ofMap

                        let bounded =
                            Map.ofList [ SemanticSeq 5L, newestArtifact ]
                            |> Assemble.ArtifactWindow.ofMap
                            |> Assemble.ArtifactWindow.withCutoff (SemanticSeq 2L) (int64 cutoffArtifact.Length)

                        Assemble.draftPreparedWithArtifacts shrunkBudget bounded projection = Assemble.draftPreparedWithArtifacts
                            shrunkBudget
                            materialized
                            projection) ] ]
