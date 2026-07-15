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
                        let catalog =
                            { revision = CatalogRevision "empty"
                              tools = [] }

                        let genesis = { constitution = [] }
                        let standing = StandingMaterial []

                        match Assemble.assemble { codeUnits = codeUnits } genesis standing catalog events with
                        | Fit prompt -> Assemble.frameCharge prompt <= int64 codeUnits
                        | Overflow _ -> true)

                testPropertyWithConfig
                    fsConfig
                    "prepared fit agrees with drafting the appended semantic history"
                    (fun (NonNegativeInt budgetSeed) (NonNegativeInt oldSizeSeed) (NonNegativeInt newSizeSeed) ->
                        let budget = { codeUnits = budgetSeed % 6000 }
                        let oldText = String.replicate (oldSizeSeed % 1000) "o"
                        let newText = String.replicate (newSizeSeed % 1000) "n"

                        let catalog =
                            { revision = CatalogRevision "empty"
                              tools = [] }

                        let genesis = { constitution = [ Text "constitution" ] }
                        let standing = StandingMaterial [ Text "pinned" ]

                        candidateHistories oldText newText
                        |> List.forall (fun (history, extra) ->
                            let actual =
                                match Assemble.prepare budget genesis standing catalog history with
                                | Error _ -> false
                                | Ok projection ->
                                    let prepared = Assemble.prepareFit budget projection
                                    Assemble.fits prepared extra

                            let expected =
                                Assemble.draft budget genesis standing catalog (history @ extra) |> Result.isOk

                            actual = expected))

                testPropertyWithConfig
                    fsConfig
                    "prepared fit agrees across every generated append boundary"
                    (fun (NonNegativeInt budgetSeed) (NonNegativeInt splitSeed) (events: Event list) ->
                        let budget = { codeUnits = budgetSeed % 6000 }
                        let splitIndex = splitSeed % (events.Length + 1)
                        let history, extra = List.splitAt splitIndex events

                        let catalog =
                            { revision = CatalogRevision "empty"
                              tools = [] }

                        let genesis = { constitution = [] }
                        let standing = StandingMaterial []

                        let actual =
                            match Assemble.prepare budget genesis standing catalog history with
                            | Error _ -> false
                            | Ok projection ->
                                let prepared = Assemble.prepareFit budget projection
                                Assemble.fits prepared extra

                        actual = (Assemble.draft budget genesis standing catalog events |> Result.isOk)) ] ]
