module Galatea.App.RuntimeScenarioEndToEndTests

open Expecto
open Galatea.TestSupport

open System
open System.IO
open System.Threading.Tasks
open System.Threading.Channels
open Galatea.Core
open Galatea.Runtime
open Galatea.App
open Galatea.App.RuntimeEndToEndSupport


// ---------------- scenarios ----------------

let ``recovery classifies spawn as crash-suspect external — inward built-ins redrive`` () =
    let b = mkHarness (modelScript []) [] ""
    Expect.isTrue (b.env.externalTool (ToolName "spawn")) "should hold" // a re-run child would repeat its external work
    Expect.isFalse (b.env.externalTool (ToolName "recall")) "should not hold"
    Expect.isFalse (b.env.externalTool (ToolName "remember")) "should not hold"

let ``the loop lives — a greeting drives a full message to a reply, then rest (committed to the ledger)`` () =
    let b = mkHarness (modelScript [ rest [ "hello, Kai" ] ]) [] ""
    let live = hears b "hi"
    Expect.contains (b.said) ("hello, Kai") "should contain"
    Expect.isFalse (live.state.active) "should not hold" // the loop rested
    Expect.isTrue (heardExactly live "hi") "should hold"
    Expect.isTrue (saidContains live "hello, Kai") "should hold"
    Expect.isNonEmpty (Store.readLedgerAfter b.dir 0) "should be non-empty" // the message is durably journaled

let ``a multi-message conversation keeps its thread across messages`` () =
    let b =
        mkHarness (modelScript [ rest [ "nice to meet you, Kai" ]; rest [ "your name is Kai" ] ]) [] ""

    hears b "my name is Kai" |> ignore
    let live = hears b "what's my name?"
    // the earlier message is still in the recent tail (rebuilt from the lossless ledger), so the thread is continuous
    Expect.isTrue (heardExactly live "my name is Kai") "should hold"
    Expect.contains (b.said) ("your name is Kai") "should contain"

let ``the model remembers, then recalls it by keyword`` () =
    // memory is a tool now: a remember CALL (sustains → the re-model call rests), then on a later message a recall CALL.
    let b =
        mkHarness
            (modelScript
                [ callC "remember" """{"content":"Kai loves the quiet of dawn"}"""
                  rest [ "I'll remember that" ]
                  callC "recall" """{"query":"dawn"}"""
                  rest [ "you love dawn" ] ])
            []
            ""

    hears b "remember that I love dawn" |> ignore
    let live = hears b "what do I love?"
    Expect.stringContains (notedText live) ("Kai loves the quiet of dawn") "should contain" // recall surfaced the written memory

    Expect.stringContains
        (Format.partsText ((b.memory.readAll ()).Result |> List.collect (fun i -> i.content)))
        ("Kai loves the quiet of dawn")
        "should contain" // and it is durably in the memory

let ``recall is honestly empty when nothing matches — never fabricated`` () =
    let b =
        mkHarness
            (modelScript
                [ callC "remember" """{"content":"a note about tea"}"""
                  rest [ "noted" ]
                  callC "recall" """{"query":"snow"}"""
                  rest [ "nothing on that" ] ])
            []
            ""

    hears b "remember tea" |> ignore
    let live = hears b "anything about snow?"
    Expect.stringContains (notedText live) ("(no matching memory)") "should contain"

let ``fs round-trip — the model writes a file in the allowed workspace, then reads it back`` () =
    let ws = tmp ()
    let path = Path.Combine(ws, "note.txt")

    let b =
        mkHarness
            (modelScript
                [ callC
                      "fs_write"
                      (sprintf
                          """{"path":%s,"content":"hello from the model"}"""
                          (System.Text.Json.JsonSerializer.Serialize path))
                  callC "fs_read" (sprintf """{"path":%s}""" (System.Text.Json.JsonSerializer.Serialize path))
                  rest [ "saved and read it back" ] ])
            [ fsAccess ws ]
            ""

    let live = hears b "save a note and read it"
    Expect.isTrue (File.Exists path) "should hold" // the file really exists on disk
    Expect.equal (File.ReadAllText path) ("hello from the model") "should be equal"
    Expect.stringContains (notedText live) ("hello from the model") "should contain" // and the read result reached the model

let ``the model runs a shell command and sees its output`` () =
    let ws = tmp ()

    let b =
        mkHarness
            (modelScript [ callC "run" """{"command":"echo hello-from-shell"}"""; rest [ "ran it" ] ])
            [ runAccess ws 30.0 ]
            ""

    let live = hears b "run echo for me"
    Expect.stringContains (notedText live) ("hello-from-shell") "should contain"

let ``recall scope history returns the transcript (heard / said / tool results)`` () =
    let b =
        mkHarness
            (modelScript
                [ rest [ "hi there" ]
                  callC "recall" """{"scope":"history"}"""
                  rest [ "that's our chat so far" ] ])
            []
            ""

    hears b "hello" |> ignore
    let live = hears b "show me our conversation"
    let h = notedText live
    Expect.stringContains (h) ("hello") "should contain" // what was heard
    Expect.stringContains (h) ("hi there") "should contain" // what was said
    // the structured transcript (not just echoed text): the channel labels reached the model via the recall tool result
    Expect.stringContains (h) ("heard") "should contain"
    Expect.stringContains (h) ("said") "should contain"

let ``status reports the live situation (the present)`` () =
    let b = mkHarness (modelScript [ callC "status" ""; rest [ "I'm well" ] ]) [] ""
    let live = hears b "how are you?"
    let s = notedText live
    Expect.stringContains (s) ("cadence:") "should contain"
    Expect.stringContains (s) ("watermark:") "should contain"

let ``skill — the model lists the procedure-documents and reads one in`` () =
    let skills = tmp ()
    File.WriteAllText(Path.Combine(skills, "deploy.md"), "Use when shipping a release.\nStep 1: tag it.")

    let b =
        mkHarness
            (modelScript
                [ callC "skill" ""
                  callC "skill" """{"name":"deploy.md"}"""
                  rest [ "I know how to deploy" ] ])
            []
            skills

    let live = hears b "what skills do you have?"
    let s = notedText live
    Expect.stringContains (s) ("deploy.md") "should contain" // listed (with its when-to-use hint)
    Expect.stringContains (s) ("Step 1: tag it.") "should contain" // and read in

let ``spawn — the model delegates a subtask to a child instance and uses its result`` () =
    // a prompt-driven model: parent emits a spawn; the child (seeded with the brief) replies; the parent reacts to it.
    let model =
        modelFn (fun p ->
            let t = promptText p

            if t.Contains "child finished the subtask" then
                rest [ "the helper reported back" ] // parent's 2nd model call: it sees the child's result
            elif t.Contains "DELEGATE-NOW" then
                rest [ "child finished the subtask" ] // the child's model call (its brief contains the marker)
            else
                callC "spawn" """{"task":"DELEGATE-NOW"}""") // parent's 1st model call: delegate

    let b = mkHarness model [] ""
    let live = hears b "please delegate this"
    Expect.stringContains (notedText live) ("child finished the subtask") "should contain" // the child's expressed result returned as a tool result
    Expect.contains (b.said) ("the helper reported back") "should contain" // and the model acted on it

let ``persistence — a memory and the conversation survive a restart`` () =
    let b =
        mkHarness
            (modelScript
                [ callC "remember" """{"content":"Kai's project is called Galatea"}"""
                  rest [ "got it" ] ])
            []
            ""

    hears b "remember my project is called Galatea" |> ignore
    restart b // simulate stopping and starting the loop again from the same store
    // after recovery the model recalls the memory and the prior words are still in the transcript
    let b2 =
        { b with
            env =
                { b.env with
                    model = modelScript [ callC "recall" """{"query":"project"}"""; rest [ "your project is Galatea" ] ] } }

    let live = hears b2 "what's my project?"
    Expect.stringContains (notedText live) ("Kai's project is called Galatea") "should contain" // the memory survived the restart

    Expect.stringContains
        ((BuiltinTools.renderHistory
            (Store.readLedgerAfter b.dir 0 |> List.map (fun r -> r.ts, r.event))
            { query = None
              id = None
              since = None
              until = None
              scope = Some "history"
              kind = None
              source = None
              limit = None }
          |> function
              | Returned p -> Format.partsText p
              | _ -> ""))
        ("got it")
        "should contain" // and the earlier words remain in the lossless transcript

let ``scheduled wake — the loop arms a wake and later calls the model on a clock input`` () =
    // arming is a wake TOOL call (seconds from now): now0 = 1000ms, 4s → an absolute Instant 5000ms.
    let b =
        mkHarness
            (modelScript
                [ callC "wake" """{"seconds":4}"""
                  rest [ "scheduled" ]
                  rest [ "model call after the scheduled wake" ] ])
            []
            ""

    hears b "mull this over and get back to me" |> ignore
    Expect.equal (Store.readWakes b.dir |> List.map (fun (Instant w) -> w)) ([ 5000L ]) "should be equal" // the scheduled wake is armed
    b.time.Value <- 5000L // the clock reaches it
    let live = drive b [ Input(Sender "clock", [ Text "(a scheduled wake is due)" ]) ] // scheduled wake arrives as a clock input; the runtime never names the topic
    Expect.contains (b.said) ("model call after the scheduled wake") "should contain" // the clock input causes the loop to model call
    Expect.isFalse (live.state.active) "should not hold"
    Expect.isEmpty (Store.readWakes b.dir) "should be empty" // the wake is disarmed once the clock input commits

let ``an unreachable model — nothing fabricated is said; the runtime surfaces a system notice`` () =
    let b = mkHarness modelFault [] ""
    let live = hears b "are you there?"
    Expect.isEmpty (b.said) "should be empty" // no words fabricated as the expressed output
    Expect.contains (b.notices) (ModelUnavailable) "should contain"
    Expect.isFalse (live.state.active) "should not hold" // the loop comes to rest honestly, not frozen

let ``a tool that gives no answer becomes an attributed ToolResolved Refused, never a fabricated success`` () =
    let ws = tmp ()

    let b =
        mkHarness
            (modelScript [ callC "run" """{"command":"sleep 5"}"""; rest [ "the tool didn't answer" ] ])
            [ runAccess ws 0.2 ]
            "" // 200ms cap, 5s command → times out

    let live = hears b "run the slow thing"
    Expect.stringContains (notedText live) ("no answer") "should contain" // honest: a tool that timed out gave no answer
    Expect.isTrue (toolRefused live "run") "should hold" // attributed to the tool, as a Refused

let ``a path outside the allowed workspace is honestly refused`` () =
    let ws = tmp ()

    let b =
        mkHarness
            (modelScript [ callC "fs_read" """{"path":"/etc/hosts"}"""; rest [ "I can't reach that" ] ])
            [ fsAccess ws ]
            ""

    let live = hears b "read /etc/hosts"
    Expect.stringContains (notedText live) ("not permitted") "should contain" // ToolAccess rejected it
    Expect.isTrue (toolRefused live "fs_read") "should hold"

let ``an unregistered tool is refused, never fabricated`` () =
    let b =
        mkHarness (modelScript [ callC "teleport" """{"to":"mars"}"""; rest [ "I have no such tool" ] ]) [] ""

    let live = hears b "teleport to mars"
    Expect.isTrue (toolRefused live "teleport") "should hold" // honest boundary: no such tool

let ``a multimodal input (an image) reaches the recent tail intact`` () =
    let b = mkHarness (modelScript [ rest [ "I see the image you shared" ] ]) [] ""

    let img =
        Image
            { hash = "abc123"
              mediaType = "image/png" }

    let live = drive b [ Input(Sender "kai", [ img; Text "what is this?" ]) ]

    Expect.isTrue
        (live.recent
         |> List.exists (fun t ->
             (match t.role with
              | User _ -> true
              | _ -> false)
             && List.contains img t.content))
        "should hold" // the image flows through, not flattened away

    Expect.contains (b.said) ("I see the image you shared") "should contain"

let ``oversized tool output is preserved losslessly — a preview + blob ref folds in, never a silent truncation`` () =
    let ws = tmp ()

    let b =
        mkHarness
            (modelScript
                [ callC "run" """{"command":"head -c 40000 /dev/zero | tr '\\000' 'x'"}"""
                  rest [ "that was a lot" ] ])
            [ runAccess ws 30.0 ]
            ""

    let live = hears b "produce a huge output"
    let n = notedText live
    Expect.stringContains (n) ("too large") "should contain" // the model is told it was bounded
    Expect.stringContains (n) ("blob") "should contain" // ...with a ref to the full, preserved output
    Expect.isTrue (n.Length < 40000) "should hold" // the folded view is a preview, not the whole

let ``several tool calls in one reply are dispatched as a joined set — all results are seen`` () =
    let ws = tmp ()

    let b =
        mkHarness
            (modelScript
                [ callsC
                      [ { tool = ToolName "run"
                          args = Args """{"command":"echo FIRST"}""" }
                        { tool = ToolName "run"
                          args = Args """{"command":"echo SECOND"}""" } ]
                  rest [ "both done" ] ])
            [ runAccess ws 30.0 ]
            ""

    let live = hears b "run both"
    let n = notedText live
    Expect.stringContains (n) ("FIRST") "should contain"
    Expect.stringContains (n) ("SECOND") "should contain" // the parallel join discharged and both results reached the model

let ``production loop: the loop answers over the real inbox and rests at EOF`` () =
    // exercises the actual Loop.run lifecycle: a message arrives on the channel, the loop cascades to a reply, and the
    // loop ends when the inbox closes (Ctrl-D / EOF) — the production entrypoint path, not just the testable core.
    let b = mkHarness (modelScript [ rest [ "I'm awake, Kai" ] ]) [] ""
    let inbox = Channel.CreateUnbounded<Sender * Part list>()
    inbox.Writer.TryWrite(Sender "kai", [ Text "good morning" ]) |> ignore
    inbox.Writer.Complete() // EOF after the one message
    (Loop.run b.env inbox.Reader b.st b.wm).Wait()
    Expect.contains (b.said) ("I'm awake, Kai") "should contain"


let tests =
    testList
        "Galatea.App.RuntimeScenarioEndToEndTests"
        [ testList
              "e2e"
              [ testCase
                    "the loop lives — a greeting drives a full message to a reply, then rest (committed to the ledger)"
                    ``the loop lives — a greeting drives a full message to a reply, then rest (committed to the ledger)``
                testCase
                    "recovery classifies spawn as crash-suspect external — inward built-ins redrive"
                    ``recovery classifies spawn as crash-suspect external — inward built-ins redrive``
                testCase
                    "a multi-message conversation keeps its thread across messages"
                    ``a multi-message conversation keeps its thread across messages``
                testCase
                    "the model remembers, then recalls it by keyword"
                    ``the model remembers, then recalls it by keyword``
                testCase
                    "recall is honestly empty when nothing matches — never fabricated"
                    ``recall is honestly empty when nothing matches — never fabricated``
                testCase
                    "fs round-trip — the model writes a file in the allowed workspace, then reads it back"
                    ``fs round-trip — the model writes a file in the allowed workspace, then reads it back``
                unixCase
                    "the model runs a shell command and sees its output"
                    ``the model runs a shell command and sees its output``
                testCase
                    "recall scope history returns the transcript (heard / said / tool results)"
                    ``recall scope history returns the transcript (heard / said / tool results)``
                testCase
                    "status reports the live situation (the present)"
                    ``status reports the live situation (the present)``
                testCase
                    "skill — the model lists the procedure-documents and reads one in"
                    ``skill — the model lists the procedure-documents and reads one in``
                testCase
                    "spawn — the model delegates a subtask to a child instance and uses its result"
                    ``spawn — the model delegates a subtask to a child instance and uses its result``
                testCase
                    "persistence — a memory and the conversation survive a restart"
                    ``persistence — a memory and the conversation survive a restart``
                testCase
                    "scheduled wake — the loop arms a wake and later calls the model on a clock input"
                    ``scheduled wake — the loop arms a wake and later calls the model on a clock input``
                testCase
                    "an unreachable model — nothing fabricated is said; the runtime surfaces a system notice"
                    ``an unreachable model — nothing fabricated is said; the runtime surfaces a system notice``
                unixCase
                    "a tool that gives no answer becomes an attributed ToolResolved Refused, never a fabricated success"
                    ``a tool that gives no answer becomes an attributed ToolResolved Refused, never a fabricated success``
                testCase
                    "a path outside the allowed workspace is honestly refused"
                    ``a path outside the allowed workspace is honestly refused``
                testCase
                    "an unregistered tool is refused, never fabricated"
                    ``an unregistered tool is refused, never fabricated``
                testCase
                    "a multimodal input (an image) reaches the recent tail intact"
                    ``a multimodal input (an image) reaches the recent tail intact``
                unixCase
                    "oversized tool output is preserved losslessly — a preview + blob ref folds in, never a silent truncation"
                    ``oversized tool output is preserved losslessly — a preview + blob ref folds in, never a silent truncation``
                unixCase
                    "several tool calls in one reply are dispatched as a joined set — all results are seen"
                    ``several tool calls in one reply are dispatched as a joined set — all results are seen``
                testCase
                    "production loop: the loop answers over the real inbox and rests at EOF"
                    ``production loop: the loop answers over the real inbox and rests at EOF`` ] ]
