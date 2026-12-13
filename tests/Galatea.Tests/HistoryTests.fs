module Galatea.Tests.HistoryTests

open Expecto
open Galatea.Core
open Galatea.Tests.Fixtures

let private interrupted id =
    let text =
        "[Interrupted: execution did not complete; inspect workspace/git before retrying]"

    Event.ToolResult
        {
            callId = id
            output = { output text with isError = true }
        }

let private rewindLog (choices: int list) =
    choices
    |> List.mapi (fun index value ->
        if value >= 0 then
            input (string index)
        else
            Event.Rewind(-int64 value % (int64 index + 1L)))
    |> entries

let history =
    testList
        "unit.history"
        [
            test "nested and chained rewinds remove discarded branches and rewind markers" {
                let log =
                    entries
                        [
                            input "a"
                            answer
                            input "b"
                            answer
                            Event.Rewind 2L
                            input "c"
                            answer
                            Event.Rewind 6L
                            Event.Rewind 2L
                            input "d"
                            answer
                            Event.Rewind 11L
                        ]

                Expect.equal (History.activePath log) [ log[0]; log[1]; log[9]; log[10] ] "sparse path"
                Expect.isEmpty (History.activePath (entries [ input "a"; Event.Rewind 0L ])) "rewind to start"
            }
            property "arbitrary rewinds agree with a prefix reference model"
            <| fun choices ->
                let log = rewindLog choices

                let expected =
                    ([], log)
                    ||> List.fold (fun path e ->
                        match e.event with
                        | Event.Rewind n -> path |> List.filter (fun item -> item.seq <= n)
                        | Event.Input _
                        | Event.ModelTurn _
                        | Event.Compaction _
                        | Event.ToolResult _ -> e :: path)

                History.activePath log = List.rev expected
            property "activePath is idempotent and preserves original ordering"
            <| fun choices ->
                let path = rewindLog choices |> History.activePath
                History.activePath path = path && List.sortBy _.seq path = path
            test "repair handles full and partial interruption in declaration order" {
                let turn = model (calls [ read "b"; read "a"; read "c" ])
                Expect.equal (History.repair (entries [ turn ])) (List.map interrupted [ "b"; "a"; "c" ]) "all missing"
                let partial = [ turn; reply "a" ]
                let repairs = History.repair (entries partial)
                Expect.equal repairs [ interrupted "b"; interrupted "c" ] "partial"
                Expect.isEmpty (History.repair (entries (partial @ repairs))) "reopening twice"
                Expect.isEmpty (History.repair (entries [ turn; reply "c"; reply "a"; reply "b" ])) "settled"
            }
            test "repair considers only active tail results, even with reused ids" {
                let turn = model (calls [ read "x" ])
                let path = entries [ turn; reply "x"; turn; reply "x"; answer; Event.Rewind 3L ]
                Expect.equal (History.repair path) [ interrupted "x" ] "discarded results do not count"
                Expect.isEmpty (History.repair (entries [ turn; reply "x"; answer ])) "terminal turn"
            }
            property "repair is a fixed point after every subset of replies"
            <| fun (answered: bool list) ->
                let requests = List.mapi (fun i _ -> read (string i)) answered
                let replies, missing = List.indexed answered |> List.partition snd
                let log = model (calls requests) :: List.map (fst >> string >> reply) replies
                let repairs = History.repair (entries log)

                repairs = List.map (fst >> string >> interrupted) missing
                && History.repair (entries (log @ repairs)) = []
            test "cutpoints require a complete set of distinct declared replies" {
                let log =
                    entries
                        [
                            input "one"
                            answer
                            model (calls [ read "a"; read "b" ])
                            reply "b"
                            reply "b"
                            reply "other"
                            reply "a"
                        ]

                Expect.equal (History.settledCutpoints log) [ 2L; 7L ] "boundaries"

                for seq in [ 0L; 1L; 3L; 4L; 5L; 6L; 8L ] do
                    Expect.isFalse (History.isSettledCutpoint log seq) "not a boundary"
                    Expect.isError (History.forkEntries log seq) "reject unsettled cut"

                Expect.isTrue (History.isSettledCutpoint log 7L) "last paired result"
            }
            test "compaction preserves whether the preceding turn was settled" {
                let first = Event.Compaction(0L, "start", None)
                let saved = Event.Compaction(3L, "saved", None)
                let log = entries [ first; input "q"; answer; saved; input "next"; saved ]
                Expect.equal (History.settledCutpoints log) [ 3L; 4L ] "only post-turn compaction settles"

                for n in [ 1L; 6L ] do
                    Expect.isFalse (History.isSettledCutpoint log n) "leading or mid-turn marker"
                    Expect.isError (History.forkEntries log n) "unsettled fork"

                Expect.isTrue (History.isSettledCutpoint log 4L) "after answer"
                Expect.equal (History.forkEntries log 4L) (Ok(List.take 4 log)) "settled fork"
            }
            test "fork renumbers multiple compactions over sparse active sequences" {
                let a = Event.Compaction(7L, "first", Some usage)
                let b = Event.Compaction(13L, "second", None)

                let log =
                    entries
                        [
                            input "one"
                            answer
                            input "gone"
                            answer
                            Event.Rewind 2L
                            input "two"
                            answer
                            a
                            input "gone"
                            answer
                            Event.Rewind 8L
                            input "three"
                            answer
                            b
                            input "later"
                        ]

                Expect.equal (History.settledCutpoints log) [ 2L; 7L; 8L; 13L; 14L ] "active only"
                Expect.isError (History.forkEntries log 4L) "discarded boundary"
                Expect.isError (History.forkEntries log 11L) "marker"

                let expected =
                    entries
                        [
                            input "one"
                            answer
                            input "two"
                            answer
                            Event.Compaction(4L, "first", Some usage)
                            input "three"
                            answer
                            Event.Compaction(7L, "second", None)
                        ]

                Expect.equal (History.forkEntries log 14L) (Ok expected) "remap cutoffs independently"
            }
            property "every settled fork is contiguous and projects like the original prefix"
            <| fun (xs: bool list) ->
                let path = ResizeArray<Event>()

                for discard in xs do
                    let n = int64 path.Count
                    path.Add(input "q")
                    path.Add answer

                    if discard then
                        path.Add(Event.Rewind n)
                    else
                        path.Add(Event.Compaction(n + 2L, "saved", None))

                let log = entries (List.ofSeq path)

                History.settledCutpoints log
                |> List.forall (fun cut ->
                    let prefix = log |> List.takeWhile (fun e -> e.seq <= cut)

                    match History.forkEntries log cut with
                    | Error _ -> false
                    | Ok fork ->
                        List.map _.seq fork = [ 1L .. int64 fork.Length ]
                        && Context.project "p" fork = Context.project "p" prefix)
        ]

let projection =
    testList
        "unit.context"
        [
            test "uncompacted history includes sequence zero" {
                let ctx = Context.project "" [ { seq = 0L; event = input "first" } ]
                Expect.equal ctx.messages [ Message.Prompt(User, "first", []) ] "no implicit cutoff"
            }
            test "latest active summary retains entries after its cutoff, including those before the marker" {
                let log =
                    entries
                        [
                            input "old"
                            answer
                            Event.Compaction(2L, "old", None)
                            input "also old"
                            answer
                            input "keep"
                            Event.Compaction(5L, "current", None)
                            answer
                            Event.Compaction(8L, "rewound", None)
                            Event.Rewind 7L
                            Event.Input(Notice, "next", [ media ])
                            model (TurnContent.Refused "no")
                        ]

                Expect.equal
                    (Context.project "prefix" log)
                    {
                        systemPrefix = "prefix"
                        summary = Some "current"
                        messages =
                            [
                                Message.Prompt(User, "keep", [])
                                Message.Prompt(Notice, "next", [ media ])
                                Message.Model [ TurnBlock.Content(ContentBlock.Text "no") ]
                            ]
                    }
                    "active window"
            }
            test "opaque blocks, arbitrary tool names, spills and consecutive result groups survive" {
                let blocks =
                    [
                        TurnBlock.Content opaque
                        TurnBlock.Call(call "note" "a")
                        TurnBlock.Call(call "anything" "b")
                    ]

                let rich =
                    {
                        callId = "a"
                        output =
                            { output "text" with
                                images = [ media ]
                                spillId = Some "file"
                            }
                    }

                let log =
                    entries
                        [
                            model (TurnContent.ToolCalls blocks)
                            Event.ToolResult rich
                            reply "b"
                            model (calls [ call "other" "c" ])
                            reply "c"
                            model (TurnContent.Truncated [ opaque ])
                            answer
                        ]

                Expect.equal
                    (Context.project "" log).messages
                    [
                        Message.Model blocks
                        Message.ToolResults [ rich; result "b" ]
                        Message.Model [ TurnBlock.Call(call "other" "c") ]
                        Message.ToolResults [ result "c" ]
                        Message.Model [ TurnBlock.Content opaque ]
                        Message.Model [ TurnBlock.Content(ContentBlock.Text "done") ]
                    ]
                    "exact transcript"
            }
        ]
