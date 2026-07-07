module Galatea.Core.PropertyTests

// Property-based tests for the pure core: the laws the algebra must hold for ALL inputs, not just the
// hand-picked examples in UnitTests.fs. FsCheck generates States/Events/Messages and shrinks any counterexample to
// its minimal form. These pin the derivation's load-bearing guarantees: decide is total, commands flow only from a
// due reply's tool calls, an absorbed ToolResolved is inert, and assemble respects the budget.

open Expecto
open Galatea.TestSupport
open Galatea.Core

let tests =
    testList
        "Galatea.Core.PropertyTests"
        [ testList
              "unit"
              [ testPropertyWithConfig
                    fsConfig
                    "decide is total — it never throws for any State and Event"
                    (fun (s: State) (e: Event) ->
                        Decide.decide s e |> ignore
                        true)

                testPropertyWithConfig
                    fsConfig
                    "decide emits commands only for a due reply's tool calls"
                    (fun (s: State) (e: Event) ->
                        let _, cmds = Decide.decide s e

                        List.isEmpty cmds
                        || (match e with
                            | Reply _ -> Decide.due s
                            | _ -> false))

                testPropertyWithConfig
                    fsConfig
                    "a ToolResolved for an unknown ToolCallId is absorbed — no state change, no commands"
                    (fun (n: int) (o: ToolOutcome) ->
                        // State.initial has an empty `pendingToolCalls`, so any ToolCallId is unknown → the completion is inert.
                        Decide.decide State.initial (ToolResolved(ToolCallId(n, 0), o)) = (State.initial, []))

                testPropertyWithConfig
                    fsConfig
                    "assemble trims recent to the budget the givens leave, keeping the newest"
                    (fun (recent: Message list) (chars: int) ->
                        // Message-granularity trim: the kept tail is a SUFFIX of recent (the newest messages), and it either fits
                        // the budget or is a single message kept whole (the live working context is never dropped). With no
                        // constitution / profile, the whole budget is the recent's; images are free, so only text/reasoning count.
                        let kept = (Assemble.assemble { chars = chars } [] [] recent { tools = [] }).recent
                        let isSuffix = (recent |> List.skip (List.length recent - List.length kept)) = kept
                        let bounded = Assemble.messagesLength kept <= max 0 chars || List.length kept <= 1
                        isSuffix && bounded) ] ]
