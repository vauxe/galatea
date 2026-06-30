module Galatea.App.E2ETests

open Expecto
open Galatea.TestSupport

// End-to-end scenarios from the USER's perspective: the whole runtime wired together exactly as Program.fs wires it
// (real FileMemory / FileBlobs / ledger + Persistence / BuiltinTools registry / WorldTools fs+run / Spawn / Skills /
// Oversized), driven through realistic conversations and operations. The ONE piece that can't be real in a test —
// the rented LLM — is a SCRIPTED mind (a fixed Reply stream, or a function of the prompt). Everything else is the
// production code path: events fold through Loop.drive, commit to disk, and the observable outcomes (the expressed
// output, what persists, what survives a restart, what reaches the recent tail) are asserted.

open System
open System.IO
open System.Threading.Tasks
open System.Threading.Channels
open Galatea.Core
open Galatea.Runtime
open Galatea.App

// ---------------- harness ----------------

let private tmp () =
    let d = Path.Combine(Path.GetTempPath(), "galatea-e2e-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory d |> ignore
    d

// scripted minds (the only non-real component). Cadence is DERIVED now: a reply with a tool call sustains (the loop
// re-thinks over the join's results), a reply with none rests — so a tool call CONSUMES THE NEXT scripted reply on the
// re-think. Memory and scheduled wake are TOOLS (remember / wake calls), never a write/arm disposition on the reply.
let private reply (say: string) (calls: ToolCall list) : Reply = { say = say; calls = calls; reasoning = None }
let private rest (words: string list) : Reply = reply (String.concat "\n" words) []
let private callC tool args : Reply = reply "" [ { tool = ToolRef tool; args = Args args } ]
let private callsC calls : Reply = reply "" calls

let private mindScript (replies: Reply list) : Mind =
    let q = System.Collections.Generic.Queue<Reply>(replies)
    { think = fun _ _ -> Task.FromResult(if q.Count > 0 then q.Dequeue() else reply "" []) } // exhausted → rest (never loops)

// what the model "sees" in a prompt, as TEXT — the framed system, plus each recent turn's content with tool
// calls/results expanded to their content (Format.partsText collapses a Result to "[result <tool>]", which would hide
// the tool's output from a prompt-driven scripted mind; here we surface the call args and the outcome text).
let private blockText (b: Block) =
    match b with
    | Text t -> t
    | Image _ -> ""
    | Call(_, _, Args a) -> a
    | Result(_, _, Returned ps) -> Format.partsText ps
    | Result(_, _, Refused r) -> r
let private promptText (p: Prompt) =
    (p.system @ (p.recent |> List.collect (fun t -> t.content))) |> List.map blockText |> String.concat "\n"
let private mindFn (f: Prompt -> Reply) : Mind = { think = fun p _ -> Task.FromResult(f p) }
let private mindFault: Mind = { think = fun _ _ -> Task.FromException<Reply>(Exception "the mind is unreachable") }

let private fsGrant ws : ToolGrant =
    { kind = "fs"; reads = [ ws ]; writes = [ ws ]; egress = []; timeoutSec = 30.0; command = ""; commandArgs = []; prefix = ""; unconfined = false; shell = ""; shellArgs = [] }
let private runGrant ws sec : ToolGrant =
    { kind = "run"; reads = [ ws ]; writes = [ ws ]; egress = []; timeoutSec = sec; command = ""; commandArgs = []; prefix = ""; unconfined = true; shell = ""; shellArgs = [] }

type Harness =
    { dir: string
      env: Env
      said: ResizeArray<string>
      streamed: ResizeArray<string>   // live text deltas surfaced mid-think (the streaming preview channel)
      usage: ResizeArray<string>      // the server's token usage per think (in=/out=), via the reportUsage sink
      notices: ResizeArray<Notice>
      time: int64 ref
      mutable st: State
      mutable wm: int }

// Wire the full runtime over a fresh store, exactly as Program does. The mind is built by `mkMind` from the instance's
// blobs + clock (the real provider adapter needs the blobs for image blocks); a scripted mind ignores them.
let private mkHarnessF (mkMind: Blobs -> (string -> unit) -> (string -> unit) -> Mind) (grants: ToolGrant list) (skillsDir: string) : Harness =
    let dir = tmp ()
    let time = ref 1000L
    let clock: Clock = { now = fun () -> Instant time.Value }
    let blobs = FileBlobs.create dir
    let said = ResizeArray<string>()
    let streamed = ResizeArray<string>()
    let usage = ResizeArray<string>()
    let notices = ResizeArray<Notice>()
    let faces: Faces = { express = (fun s -> said.Add s; Task.FromResult()); stream = (fun d -> streamed.Add d); notify = (fun n -> notices.Add n; Task.FromResult()) }
    let mind = mkMind blobs faces.stream (fun u -> usage.Add u) // faces first, so a streaming adapter surfaces live deltas + usage through it
    let memory = FileMemory.create dir clock
    Store.init dir
    let budget: unit -> Budget = fun () -> { chars = 24000 }
    let recentBound, timeout = 64, TimeSpan.FromSeconds 120.0 // 120s per-think deadline (a real LLM call can take seconds; instant for a scripted mind)
    let toolTimeout = TimeSpan.FromSeconds 120.0 // the generous per-invoke backstop (separate from the think timeout)

    let provisioned, _ = WorldTools.provision dir blobs grants
    let statusSnapshot = ref RuntimeStatus.empty
    let renderStatus () : Outcome =
        let rs = statusSnapshot.Value
        let wakes = (try Store.readWakes dir |> List.map (fun (Instant w) -> string w) with _ -> []) |> String.concat ","
        Returned [ Text(sprintf "cadence: %s\nin-flight: %d\nwatermark: %d\narmed wakes: %s" (if rs.atRest then "at rest" else "thinking") rs.inFlight rs.watermark wakes) ]
    let recallHistory (f: BuiltinTools.RecallFilter) : Outcome =
        BuiltinTools.renderHistory (Store.readLedgerAfter dir 0 |> List.map (fun r -> r.ts, r.event)) f
    // the SAME tool wiring Program uses (spawn + skill on the provisioned world, bounded once, inward built-ins on
    // top) — via Wiring.buildTools, so the harness can't drift from production.
    let tools =
        Wiring.buildTools
            { blobs = blobs; memory = memory; spawnMind = mind; clock = clock; armWake = Store.armWake dir; budget = budget
              recentBound = recentBound; timeout = timeout; toolTimeout = toolTimeout
              world = provisioned; grants = grants; parentStore = dir; deferred = Set.empty; skillsDir = skillsDir
              status = Some renderStatus; recall = Some recallHistory }

    let env: Env =
        { dir = dir; mind = mind; memory = memory; tools = tools; faces = faces; clock = clock
          budget = budget; recentBound = recentBound; timeout = timeout; toolTimeout = toolTimeout
          pace = (fun () -> Task.FromResult())
          constitution = (fun () -> [ Text "I am Galatea — native to the model." ])
          profile = (fun () -> FileMemory.readProfile dir)
          report = (fun rs -> statusSnapshot.Value <- rs)
          notePromptChars = ignore }
    Store.writeSnapshot dir 0 State.initial // genesis anchor (no seed copy needed — constitution is furnished directly)
    { dir = dir; env = env; said = said; streamed = streamed; usage = usage; notices = notices; time = time; st = State.initial; wm = 0 }

// the scripted-mind harness used by the deterministic scenarios above (the mind ignores the runtime substrate)
let private mkHarness (mind: Mind) (grants: ToolGrant list) (skillsDir: string) : Harness = mkHarnessF (fun _ _ _ -> mind) grants skillsDir

// fold a batch of events to rest (the production loop's testable core), threading the durable state forward
let private drive (b: Harness) (events: Event list) : Live =
    let live = (Loop.drive b.env b.st b.wm events).Result
    b.st <- live.state
    b.wm <- live.wm
    live

let private hears (b: Harness) (text: string) : Live = drive b [ Perceived(Sender "kai", [ Text text ]) ]
// simulate a process restart: recover the durable state from disk, exactly as Program does on wake
let private restart (b: Harness) =
    let wm, st = Persistence.recover b.dir (fun () -> State.initial)
    b.st <- st
    b.wm <- wm

// the tool results in the recent tail (Tool turns carry a Result block) — what the model "noted" from its tools
let private notedText (live: Live) =
    live.recent
    |> List.collect (fun t -> t.content)
    |> List.choose (function Result(_, _, o) -> Some(match o with Returned ps -> Format.partsText ps | Refused r -> "refused — " + r) | _ -> None)
    |> String.concat "\n"

// did a named tool surface a Refused result in the tail (the honest boundary), attributed to that tool?
let private toolRefused (live: Live) (name: string) =
    live.recent
    |> List.collect (fun t -> t.content)
    |> List.exists (function Result(_, ToolRef t, Refused _) -> t = name | _ -> false)

// a User (perception) turn carrying exactly this text reached the tail
let private heardExactly (live: Live) (text: string) =
    live.recent |> List.exists (fun t -> (match t.role with User _ -> true | _ -> false) && t.content = [ Text text ])
// an Assistant (spoken) turn containing this text reached the tail
let private saidContains (live: Live) (text: string) =
    live.recent |> List.exists (fun t -> t.role = Assistant && t.content |> List.exists (function Text x -> x.Contains text | _ -> false))

// ---------------- scenarios ----------------

let ``E2E: the loop lives — a greeting drives a full turn to a reply, then rest (committed to the ledger)`` () =
    let b = mkHarness (mindScript [ rest [ "hello, Kai" ] ]) [] ""
    let live = hears b "hi"
    Expect.contains (b.said) ("hello, Kai") "should contain"
    Expect.isFalse (live.state.active) "should not hold" // the loop rested
    Expect.isTrue (heardExactly live "hi") "should hold"
    Expect.isTrue (saidContains live "hello, Kai") "should hold"
    Expect.isNonEmpty (Store.readLedgerAfter b.dir 0) "should be non-empty" // the turn is durably journaled

let ``E2E: a multi-turn conversation keeps its thread across turns`` () =
    let b = mkHarness (mindScript [ rest [ "nice to meet you, Kai" ]; rest [ "your name is Kai" ] ]) [] ""
    hears b "my name is Kai" |> ignore
    let live = hears b "what's my name?"
    // the earlier turn is still in the recent tail (rebuilt from the lossless ledger), so the thread is continuous
    Expect.isTrue (heardExactly live "my name is Kai") "should hold"
    Expect.contains (b.said) ("your name is Kai") "should contain"

let ``E2E: the model remembers, then recalls it by keyword`` () =
    // memory is a tool now: a remember CALL (sustains → the re-think rests), then on a later turn a recall CALL.
    let b = mkHarness (mindScript [ callC "remember" """{"content":"Kai loves the quiet of dawn"}""";
                                  rest [ "I'll remember that" ];
                                  callC "recall" """{"query":"dawn"}""";
                                  rest [ "you love dawn" ] ]) [] ""
    hears b "remember that I love dawn" |> ignore
    let live = hears b "what do I love?"
    Expect.stringContains (notedText live) ("Kai loves the quiet of dawn") "should contain" // recall surfaced the written memory
    Expect.stringContains (Format.partsText ((b.env.memory.readAll ()).Result |> List.collect (fun i -> i.content))) ("Kai loves the quiet of dawn") "should contain" // and it is durably in the memory

let ``E2E: recall is honestly empty when nothing matches — never fabricated`` () =
    let b = mkHarness (mindScript [ callC "remember" """{"content":"a note about tea"}""";
                                  rest [ "noted" ];
                                  callC "recall" """{"query":"snow"}""";
                                  rest [ "nothing on that" ] ]) [] ""
    hears b "remember tea" |> ignore
    let live = hears b "anything about snow?"
    Expect.stringContains (notedText live) ("(no matching memory)") "should contain"

let ``E2E: fs round-trip — the model writes a file in the granted workspace, then reads it back`` () =
    let ws = tmp ()
    let path = Path.Combine(ws, "note.txt")
    let b = mkHarness (mindScript [ callC "fs_write" (sprintf """{"path":%s,"content":"hello from the model"}""" (System.Text.Json.JsonSerializer.Serialize path));
                                  callC "fs_read" (sprintf """{"path":%s}""" (System.Text.Json.JsonSerializer.Serialize path));
                                  rest [ "saved and read it back" ] ]) [ fsGrant ws ] ""
    let live = hears b "save a note and read it"
    Expect.isTrue (File.Exists path) "should hold" // the file really exists on disk
    Expect.equal (File.ReadAllText path) ("hello from the model") "should be equal"
    Expect.stringContains (notedText live) ("hello from the model") "should contain" // and the read result reached the model

let ``E2E: the model runs a shell command and sees its output`` () =
    let ws = tmp ()
    let b = mkHarness (mindScript [ callC "run" """{"command":"echo hello-from-shell"}"""; rest [ "ran it" ] ]) [ runGrant ws 30.0 ] ""
    let live = hears b "run echo for me"
    Expect.stringContains (notedText live) ("hello-from-shell") "should contain"

let ``E2E: recall scope history returns the transcript (heard / said / tool results)`` () =
    let b = mkHarness (mindScript [ rest [ "hi there" ];
                                  callC "recall" """{"scope":"history"}""";
                                  rest [ "that's our chat so far" ] ]) [] ""
    hears b "hello" |> ignore
    let live = hears b "show me our conversation"
    let h = notedText live
    Expect.stringContains (h) ("hello") "should contain" // what was heard
    Expect.stringContains (h) ("hi there") "should contain" // what was said
    // the structured transcript (not just echoed text): the channel labels reached the model via the recall tool result
    Expect.stringContains (h) ("heard") "should contain"
    Expect.stringContains (h) ("said") "should contain"

let ``E2E: status reports the live situation (the present)`` () =
    let b = mkHarness (mindScript [ callC "status" ""; rest [ "I'm well" ] ]) [] ""
    let live = hears b "how are you?"
    let s = notedText live
    Expect.stringContains (s) ("cadence:") "should contain"
    Expect.stringContains (s) ("watermark:") "should contain"

let ``E2E: skill — the model lists the procedure-documents and reads one in`` () =
    let skills = tmp ()
    File.WriteAllText(Path.Combine(skills, "deploy.md"), "Use when shipping a release.\nStep 1: tag it.")
    let b = mkHarness (mindScript [ callC "skill" "";
                                  callC "skill" """{"name":"deploy.md"}""";
                                  rest [ "I know how to deploy" ] ]) [] skills
    let live = hears b "what skills do you have?"
    let s = notedText live
    Expect.stringContains (s) ("deploy.md") "should contain" // listed (with its when-to-use hint)
    Expect.stringContains (s) ("Step 1: tag it.") "should contain" // and read in

let ``E2E: spawn — the model delegates a subtask to a child instance and uses its result`` () =
    // a prompt-driven mind: parent emits a spawn; the child (seeded with the brief) replies; the parent reacts to it.
    let mind =
        mindFn (fun p ->
            let t = promptText p
            if t.Contains "child finished the subtask" then rest [ "the helper reported back" ] // parent's 2nd think: it sees the child's result
            elif t.Contains "DELEGATE-NOW" then rest [ "child finished the subtask" ] // the child's think (its brief contains the marker)
            else callC "spawn" """{"task":"DELEGATE-NOW"}""") // parent's 1st think: delegate
    let b = mkHarness mind [] ""
    let live = hears b "please delegate this"
    Expect.stringContains (notedText live) ("child finished the subtask") "should contain" // the child's expressed result returned as a tool result
    Expect.contains (b.said) ("the helper reported back") "should contain" // and the model acted on it

let ``E2E: persistence — a memory and the conversation survive a restart`` () =
    let b = mkHarness (mindScript [ callC "remember" """{"content":"Kai's project is called Galatea"}"""; rest [ "got it" ] ]) [] ""
    hears b "remember my project is called Galatea" |> ignore
    restart b // simulate stopping and starting the loop again from the same store
    // after recovery the model recalls the memory and the prior words are still in the transcript
    let b2 =
        { b with
            env =
                { b.env with
                    mind = mindScript [ callC "recall" """{"query":"project"}"""; rest [ "your project is Galatea" ] ] } }
    let live = hears b2 "what's my project?"
    Expect.stringContains (notedText live) ("Kai's project is called Galatea") "should contain" // the memory survived the restart
    Expect.stringContains ((BuiltinTools.renderHistory (Store.readLedgerAfter b.dir 0 |> List.map (fun r -> r.ts, r.event)) { query = None; id = None; since = None; until = None; scope = Some "history"; kind = None; source = None; limit = None } |> function Returned p -> Format.partsText p | _ -> "")) ("got it") "should contain" // and the earlier words remain in the lossless transcript

let ``E2E: scheduled wake — the loop arms a wake and later thinks on a clock perception`` () =
    // arming is a wake TOOL call (seconds from now): now0 = 1000ms, 4s → an absolute Instant 5000ms.
    let b = mkHarness (mindScript [ callC "wake" """{"seconds":4}""";
                                  rest [ "scheduled" ];
                                  rest [ "thinking after the scheduled wake" ] ]) [] ""
    hears b "mull this over and get back to me" |> ignore
    Expect.equal (Store.readWakes b.dir |> List.map (fun (Instant w) -> w)) ([ 5000L ]) "should be equal" // the scheduled wake is armed
    b.time.Value <- 5000L // the clock reaches it
    let live = drive b [ Perceived(Sender "clock", [ Text "(a scheduled wake is due)" ]) ] // scheduled wake arrives as a clock perception; the runtime never names the topic
    Expect.contains (b.said) ("thinking after the scheduled wake") "should contain" // the clock perception causes the loop to think
    Expect.isFalse (live.state.active) "should not hold"
    Expect.isEmpty (Store.readWakes b.dir) "should be empty" // the wake is disarmed once the clock perception commits

let ``E2E: an unreachable mind — nothing fabricated is said; the runtime surfaces a system notice`` () =
    let b = mkHarness mindFault [] ""
    let live = hears b "are you there?"
    Expect.isEmpty (b.said) "should be empty" // no words fabricated as the expressed output
    Expect.contains (b.notices) (MindUnreachable) "should contain"
    Expect.isFalse (live.state.active) "should not hold" // the loop comes to rest honestly, not frozen

let ``E2E: a tool that gives no answer becomes an attributed Invoked Refused, never a fabricated success`` () =
    let ws = tmp ()
    let b = mkHarness (mindScript [ callC "run" """{"command":"sleep 5"}"""; rest [ "the tool didn't answer" ] ]) [ runGrant ws 0.2 ] "" // 200ms cap, 5s command → times out
    let live = hears b "run the slow thing"
    Expect.stringContains (notedText live) ("no answer") "should contain" // honest: a tool that timed out gave no answer
    Expect.isTrue (toolRefused live "run") "should hold" // attributed to the tool, as a Refused

let ``E2E: a path outside the granted workspace is honestly refused`` () =
    let ws = tmp ()
    let b = mkHarness (mindScript [ callC "fs_read" """{"path":"/etc/hosts"}"""; rest [ "I can't reach that" ] ]) [ fsGrant ws ] ""
    let live = hears b "read /etc/hosts"
    Expect.stringContains (notedText live) ("not permitted") "should contain" // the Capability boundary refused it
    Expect.isTrue (toolRefused live "fs_read") "should hold"

let ``E2E: an unregistered tool is refused, never fabricated`` () =
    let b = mkHarness (mindScript [ callC "teleport" """{"to":"mars"}"""; rest [ "I have no such tool" ] ]) [] ""
    let live = hears b "teleport to mars"
    Expect.isTrue (toolRefused live "teleport") "should hold" // honest boundary: no such tool

let ``E2E: a multimodal perception (an image) reaches the recent tail intact`` () =
    let b = mkHarness (mindScript [ rest [ "I see the image you shared" ] ]) [] ""
    let img = Image { hash = "abc123"; mediaType = "image/png" }
    let live = drive b [ Perceived(Sender "kai", [ img; Text "what is this?" ]) ]
    Expect.isTrue (live.recent |> List.exists (fun t -> (match t.role with User _ -> true | _ -> false) && List.contains img t.content)) "should hold" // the image flows through, not flattened away
    Expect.contains (b.said) ("I see the image you shared") "should contain"

let ``E2E: oversized tool output is preserved losslessly — a head + blob ref folds in, never a silent truncation`` () =
    let ws = tmp ()
    let b = mkHarness (mindScript [ callC "run" """{"command":"head -c 40000 /dev/zero | tr '\\000' 'x'"}"""; rest [ "that was a lot" ] ]) [ runGrant ws 30.0 ] ""
    let live = hears b "produce a huge output"
    let n = notedText live
    Expect.stringContains (n) ("too large") "should contain" // the model is told it was bounded
    Expect.stringContains (n) ("blob") "should contain" // ...with a ref to the full, preserved output
    Expect.isTrue (n.Length < 40000) "should hold" // the folded view is a head, not the whole

let ``E2E: several tool calls in one thought are dispatched as a joined set — all results are seen`` () =
    let ws = tmp ()
    let b = mkHarness (mindScript [ callsC [ { tool = ToolRef "run"; args = Args """{"command":"echo FIRST"}""" };
                                           { tool = ToolRef "run"; args = Args """{"command":"echo SECOND"}""" } ];
                                  rest [ "both done" ] ]) [ runGrant ws 30.0 ] ""
    let live = hears b "run both"
    let n = notedText live
    Expect.stringContains (n) ("FIRST") "should contain"
    Expect.stringContains (n) ("SECOND") "should contain" // the parallel join discharged and both results reached the model

let ``E2E (production loop): the loop answers over the real inbox and rests at EOF`` () =
    // exercises the actual Loop.run lifecycle: a message arrives on the channel, the loop cascades to a reply, and the
    // loop ends when the inbox closes (Ctrl-D / EOF) — the production entrypoint path, not just the testable core.
    let b = mkHarness (mindScript [ rest [ "I'm awake, Kai" ] ]) [] ""
    let inbox = Channel.CreateUnbounded<Sender * Block list>()
    inbox.Writer.TryWrite(Sender "kai", [ Text "good morning" ]) |> ignore
    inbox.Writer.Complete() // EOF after the one message
    (Loop.run b.env inbox.Reader b.st b.wm).Wait()
    Expect.contains (b.said) ("I'm awake, Kai") "should contain"

// ---------------- model calls over a LOCAL fake provider (deterministic; exercises the REAL MindAdapter HTTP path) ----------------
// These build the runtime with the production MindAdapter.openAi adapter pointed at a local HttpListener returning canned
// OpenAI-shaped responses — so the real request-building / response-parsing / wire→Reply path runs end-to-end with no
// key and no network, only the model's *reasoning* stubbed. (The opt-in tests below use the actual model.)

let private freePort () =
    let l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0)
    l.Start()
    let p = (l.LocalEndpoint :?> System.Net.IPEndPoint).Port
    l.Stop()
    p

// native OpenAI Chat Completions responses are now an SSE stream (the adapter assembles delta fragments): a text reply
// is a content delta + [DONE]; a tool call is a tool_calls[index] fragment + [DONE]. `arguments` is a JSON *string*.
let private jstr (s: string) = System.Text.Json.JsonSerializer.Serialize s
let private withEnv (name: string) (value: string) (f: unit -> unit) =
    let previous = Environment.GetEnvironmentVariable name
    Environment.SetEnvironmentVariable(name, value)
    try f()
    finally Environment.SetEnvironmentVariable(name, previous)

let private sse (json: string) = sprintf "data: %s\n\n" json
let private chatDone = sse "[DONE]"
let private openAiSay (text: string) =
    sse (sprintf """{"choices":[{"delta":{"content":%s}}]}""" (jstr text))
    + sse """{"choices":[],"usage":{"prompt_tokens":11,"completion_tokens":7}}""" // the include_usage final chunk
    + chatDone
let private openAiToolCall (tool: string) (argsJson: string) =
    sse (sprintf """{"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"name":%s,"arguments":%s}}]}}]}""" (jstr tool) (jstr argsJson)) + chatDone

// native OpenAI Responses-API responses are an SSE stream (the adapter reads `data:` event lines): a text reply streams
// an output_text.delta (the live preview) then a message output_item.done; a tool call is a function_call
// output_item.done; every stream ends on response.completed. The adapter assembles the done items (reusing the
// non-streaming parser) and surfaces the deltas live.
let private responsesSay (text: string) =
    sse (sprintf """{"type":"response.output_text.delta","delta":%s}""" (jstr text))
    + sse (sprintf """{"type":"response.output_item.done","item":{"type":"message","role":"assistant","content":[{"type":"output_text","text":%s}]}}""" (jstr text))
    + sse """{"type":"response.completed","response":{"usage":{"input_tokens":11,"output_tokens":7}}}"""
let private responsesToolCall (tool: string) (argsJson: string) =
    sse (sprintf """{"type":"response.output_item.done","item":{"type":"function_call","call_id":"call_1","name":%s,"arguments":%s}}""" (jstr tool) (jstr argsJson))
    + sse """{"type":"response.completed","response":{}}"""

// native Anthropic Messages SSE (the adapter assembles content_block deltas): a text reply opens a text block and
// streams a text_delta; a tool use opens a tool_use block and streams an input_json_delta.
let private anthropicSay (text: string) =
    sse """{"type":"message_start","message":{"usage":{"input_tokens":11}}}"""
    + sse """{"type":"content_block_start","index":0,"content_block":{"type":"text"}}"""
    + sse (sprintf """{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":%s}}""" (jstr text))
    + sse """{"type":"content_block_stop","index":0}"""
    + sse """{"type":"message_delta","usage":{"output_tokens":7}}"""
    + sse """{"type":"message_stop"}"""
let private anthropicToolUse (tool: string) (argsJson: string) =
    sse """{"type":"message_start","message":{"usage":{"input_tokens":11}}}"""
    + sse (sprintf """{"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"tu_1","name":%s}}""" (jstr tool))
    + sse (sprintf """{"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":%s}}""" (jstr argsJson))
    + sse """{"type":"content_block_stop","index":0}"""
    + sse """{"type":"message_delta","usage":{"output_tokens":7}}"""
    + sse """{"type":"message_stop"}"""

// serve canned `responses` (one per think, in order) from a localhost listener; the request body is drained and
// ignored. `fallback` is returned (provider-shaped) once the queue is exhausted, so a stray think can't deadlock.
let private withFakeProvider (fallback: string) (responses: string list) (f: string -> unit) =
    let port = freePort ()
    let prefix = sprintf "http://localhost:%d/" port
    let listener = new System.Net.HttpListener()
    listener.Prefixes.Add prefix
    listener.Start()
    let q = System.Collections.Concurrent.ConcurrentQueue<string>(responses)
    let serve () =
        try
            while listener.IsListening do
                let ctx = listener.GetContext()
                (new IO.StreamReader(ctx.Request.InputStream)).ReadToEnd() |> ignore // drain the request
                let body = match q.TryDequeue() with | true, r -> r | _ -> fallback
                let bytes = Text.Encoding.UTF8.GetBytes body
                ctx.Response.ContentType <- "application/json"
                ctx.Response.OutputStream.Write(bytes, 0, bytes.Length)
                ctx.Response.OutputStream.Close()
        with _ -> ()
    System.Threading.Thread(System.Threading.ThreadStart serve, IsBackground = true).Start()
    try f (prefix.TrimEnd('/'))
    finally listener.Stop()

let private withFakeOpenAi (responses: string list) (f: string -> unit) = withFakeProvider (openAiSay "(no scripted response)") responses f
let private withFakeResponses (responses: string list) (f: string -> unit) = withFakeProvider (responsesSay "(no scripted response)") responses f
let private withFakeAnthropic (responses: string list) (f: string -> unit) = withFakeProvider (anthropicSay "(no scripted response)") responses f

// serve HTTP 503 for the first `failures` requests, then the canned `success` SSE — drives the transient-retry path
// (sendWithRetry must absorb the blip and recover within its budget, not fabricate a fault).
let private withFlakyProvider (failures: int) (success: string) (f: string -> unit) =
    let port = freePort ()
    let prefix = sprintf "http://localhost:%d/" port
    let listener = new System.Net.HttpListener()
    listener.Prefixes.Add prefix
    listener.Start()
    let count = ref 0
    let serve () =
        try
            while listener.IsListening do
                let ctx = listener.GetContext()
                (new IO.StreamReader(ctx.Request.InputStream)).ReadToEnd() |> ignore
                let n = System.Threading.Interlocked.Increment count
                let body =
                    if n <= failures then
                        ctx.Response.StatusCode <- 503 // a momentary overload — retryable
                        "{\"error\":\"overloaded\"}"
                    else
                        ctx.Response.ContentType <- "application/json"
                        success
                let bytes = Text.Encoding.UTF8.GetBytes body
                ctx.Response.OutputStream.Write(bytes, 0, bytes.Length)
                ctx.Response.OutputStream.Close()
        with _ -> ()
    System.Threading.Thread(System.Threading.ThreadStart serve, IsBackground = true).Start()
    try f (prefix.TrimEnd('/'))
    finally listener.Stop()

// like withFakeResponses, but hands the callback the list of REQUEST bodies seen (in order) so a test can assert what
// the adapter actually put on the wire (e.g. that a continuation replays the encrypted reasoning item).
let private withFakeResponsesCapturing (responses: string list) (f: string -> ResizeArray<string> -> unit) =
    let captured = ResizeArray<string>()
    let port = freePort ()
    let prefix = sprintf "http://localhost:%d/" port
    let listener = new System.Net.HttpListener()
    listener.Prefixes.Add prefix
    listener.Start()
    let q = System.Collections.Concurrent.ConcurrentQueue<string>(responses)
    let serve () =
        try
            while listener.IsListening do
                let ctx = listener.GetContext()
                let body = (new IO.StreamReader(ctx.Request.InputStream)).ReadToEnd()
                lock captured (fun () -> captured.Add body)
                let resp = match q.TryDequeue() with | true, r -> r | _ -> responsesSay "(no scripted response)"
                let bytes = Text.Encoding.UTF8.GetBytes resp
                ctx.Response.ContentType <- "application/json"
                ctx.Response.OutputStream.Write(bytes, 0, bytes.Length)
                ctx.Response.OutputStream.Close()
        with _ -> ()
    System.Threading.Thread(System.Threading.ThreadStart serve, IsBackground = true).Start()
    try f (prefix.TrimEnd('/')) captured
    finally listener.Stop()

// the openAi adapter takes (model baseUrl key blobs) — no clock (scheduled wake is a tool, the adapter never needs it)
// serve a SCRIPTED sequence of (statusCode, body) — one per request, in order; `fallback` (200) once exhausted. Lets a
// test drive a precise request-by-request script (e.g. 200, then a context-overflow 400, then 200 on the smaller retry).
let private withScriptedProvider (script: (int * string) list) (fallback: string) (f: string -> unit) =
    let port = freePort ()
    let prefix = sprintf "http://localhost:%d/" port
    let listener = new System.Net.HttpListener()
    listener.Prefixes.Add prefix
    listener.Start()
    let q = System.Collections.Concurrent.ConcurrentQueue<int * string>(script)
    let serve () =
        try
            while listener.IsListening do
                let ctx = listener.GetContext()
                (new IO.StreamReader(ctx.Request.InputStream)).ReadToEnd() |> ignore
                let status, body = match q.TryDequeue() with | true, sb -> sb | _ -> (200, fallback)
                ctx.Response.StatusCode <- status
                if status >= 200 && status < 300 then ctx.Response.ContentType <- "application/json"
                let bytes = Text.Encoding.UTF8.GetBytes body
                ctx.Response.OutputStream.Write(bytes, 0, bytes.Length)
                ctx.Response.OutputStream.Close()
        with _ -> ()
    System.Threading.Thread(System.Threading.ThreadStart serve, IsBackground = true).Start()
    try f (prefix.TrimEnd('/'))
    finally listener.Stop()

// serve the canned anthropic SSE, recording the Authorization header of each request into `sink` — to prove the key is
// re-resolved per request (rotation), not captured once.
let private withAuthCapturingAnthropic (sink: ResizeArray<string>) (f: string -> unit) =
    let port = freePort ()
    let prefix = sprintf "http://localhost:%d/" port
    let listener = new System.Net.HttpListener()
    listener.Prefixes.Add prefix
    listener.Start()
    let serve () =
        try
            while listener.IsListening do
                let ctx = listener.GetContext()
                (new IO.StreamReader(ctx.Request.InputStream)).ReadToEnd() |> ignore
                lock sink (fun () -> sink.Add(ctx.Request.Headers.["Authorization"] |> Option.ofObj |> Option.defaultValue ""))
                let bytes = Text.Encoding.UTF8.GetBytes(anthropicSay "ok")
                ctx.Response.ContentType <- "application/json"
                ctx.Response.OutputStream.Write(bytes, 0, bytes.Length)
                ctx.Response.OutputStream.Close()
        with _ -> ()
    System.Threading.Thread(System.Threading.ThreadStart serve, IsBackground = true).Start()
    try f (prefix.TrimEnd('/'))
    finally listener.Stop()

let private openAiMind baseUrl : Blobs -> (string -> unit) -> (string -> unit) -> Mind = fun blobs stream usage -> MindAdapter.openAi "test-model" baseUrl (fun () -> "test-key") blobs None stream usage
let private responsesMind baseUrl : Blobs -> (string -> unit) -> (string -> unit) -> Mind = fun blobs stream usage -> MindAdapter.responses "test-model" baseUrl (fun () -> "test-key") blobs None None stream usage
let private responsesReasoningMind baseUrl : Blobs -> (string -> unit) -> (string -> unit) -> Mind = fun blobs stream usage -> MindAdapter.responses "test-model" baseUrl (fun () -> "test-key") blobs None (Some "high") stream usage
let private anthropicMind baseUrl : Blobs -> (string -> unit) -> (string -> unit) -> Mind = fun blobs stream usage -> MindAdapter.anthropic "test-model" baseUrl (fun () -> "test-key") blobs 1024 None stream usage

let ``E2E (real adapter, fake provider): the model greets back through the actual request/response path`` () =
    withFakeOpenAi [ openAiSay "hello, Kai" ] (fun baseUrl ->
        let b = mkHarnessF (openAiMind baseUrl) [] ""
        hears b "hi" |> ignore
        Expect.contains (b.said) ("hello, Kai") "should contain"
        Expect.contains (b.usage) ("in=11 out=7") "the server's token usage was reported for status (observability)")

let ``E2E (real adapter, fake provider): the model calls a tool natively, then replies with its result`` () =
    let ws = tmp ()
    let path = Path.Combine(ws, "wire-note.txt")
    let argsJson = sprintf """{"path":%s,"content":"WIRED"}""" (System.Text.Json.JsonSerializer.Serialize path)
    withFakeOpenAi [ openAiToolCall "fs_write" argsJson; openAiSay "wrote it" ] (fun baseUrl ->
        let b = mkHarnessF (openAiMind baseUrl) [ fsGrant ws ] ""
        hears b "write a note" |> ignore
        Expect.isTrue (File.Exists path) "should hold" // the native tool call really ran the fs tool
        Expect.equal (File.ReadAllText path) ("WIRED") "should be equal"
        Expect.contains (b.said) ("wrote it") "should contain") // and the next think (over the tool result) replied

let ``E2E (real adapter): a transient 503 is retried with backoff, then succeeds`` () =
    // a flaky provider: the first request gets a 503 (overloaded), the next succeeds. The adapter must retry (a transient
    // failure is not "the mind is unreachable") and surface the eventual reply, not fault on the first blip.
    let port = freePort ()
    let prefix = sprintf "http://localhost:%d/" port
    let listener = new System.Net.HttpListener()
    listener.Prefixes.Add prefix
    listener.Start()
    let count = ref 0
    let serve () =
        try
            while listener.IsListening do
                let ctx = listener.GetContext()
                (new IO.StreamReader(ctx.Request.InputStream)).ReadToEnd() |> ignore
                let n = System.Threading.Interlocked.Increment count
                let resp = ctx.Response
                let bytes =
                    if n = 1 then
                        resp.StatusCode <- 503
                        Text.Encoding.UTF8.GetBytes "{\"error\":\"overloaded\"}"
                    else
                        resp.ContentType <- "application/json"
                        Text.Encoding.UTF8.GetBytes(openAiSay "hello after retry")
                resp.OutputStream.Write(bytes, 0, bytes.Length)
                resp.OutputStream.Close()
        with _ -> ()
    System.Threading.Thread(System.Threading.ThreadStart serve, IsBackground = true).Start()
    try
        let b = mkHarnessF (openAiMind (prefix.TrimEnd('/'))) [] ""
        hears b "hi" |> ignore
        Expect.contains (b.said) ("hello after retry") "the transient 503 was retried and then succeeded"
        Expect.isTrue (count.Value >= 2) "the request was retried (the server saw at least two attempts)"
    finally
        listener.Stop()

let ``E2E (real adapter, fake provider): a reply with only text (no tool call) becomes plain speech`` () =
    withFakeOpenAi [ openAiSay "just talking, no tool" ] (fun baseUrl ->
        let b = mkHarnessF (openAiMind baseUrl) [] ""
        let live = hears b "hi"
        Expect.contains (b.said) ("just talking, no tool") "should contain" // the assistant text is spoken
        Expect.isFalse (live.state.active) "should not hold")

let ``E2E (real adapter, fake provider): Chat SSE accumulates content + tool-call args split across multiple chunks`` () =
    // the central streaming risk: per-index fragment accumulation must NOT reset each chunk. Split the spoken text across
    // two content deltas, and a tool_call's arguments across two chunks (name only in the first) — the assembler must
    // concatenate both correctly.
    let ws = tmp ()
    let path = Path.Combine(ws, "split.txt")
    let argsFull = sprintf """{"path":%s,"content":"SPLIT"}""" (jstr path)
    let mid = argsFull.Length / 2
    let frag1, frag2 = argsFull.Substring(0, mid), argsFull.Substring(mid)
    let stream =
        sse """{"choices":[{"delta":{"content":"multi-"}}]}"""
        + sse """{"choices":[{"delta":{"content":"chunk"}}]}"""
        + sse (sprintf """{"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"name":"fs_write","arguments":%s}}]}}]}""" (jstr frag1))
        + sse (sprintf """{"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":%s}}]}}]}""" (jstr frag2))
        + chatDone
    withFakeOpenAi [ stream; openAiSay "done" ] (fun baseUrl ->
        let b = mkHarnessF (openAiMind baseUrl) [ fsGrant ws ] ""
        hears b "go" |> ignore
        Expect.contains (b.said) ("multi-chunk") "the content fragments accumulated into the spoken text"
        Expect.isTrue (File.Exists path) "the tool ran — its arguments accumulated across chunks into valid JSON"
        Expect.equal (File.ReadAllText path) ("SPLIT") "the split arguments assembled correctly")

let ``E2E (real adapter, fake provider): the Responses API path greets back through the actual request/response path`` () =
    withFakeResponses [ responsesSay "hello from Responses" ] (fun baseUrl ->
        let b = mkHarnessF (responsesMind baseUrl) [] ""
        hears b "hi" |> ignore
        Expect.contains (b.said) ("hello from Responses") "should contain") // the real responsesInput/responsesBody/extractResponses path ran
let ``E2E (real adapter, fake provider): the Responses SSE stream surfaces text deltas live to the face`` () =
    withFakeResponses [ responsesSay "live tokens" ] (fun baseUrl ->
        let b = mkHarnessF (responsesMind baseUrl) [] ""
        hears b "hi" |> ignore
        Expect.contains (b.said) ("live tokens") "the assembled reply still surfaces canonically"
        Expect.isTrue (b.streamed |> Seq.exists (fun d -> d.Contains "live tokens")) "the output_text.delta surfaced live through faces.stream"
        Expect.contains (b.usage) ("in=11 out=7") "response.completed usage was reported for status")

let ``E2E (real adapter, fake provider): the Responses API path calls a tool natively, then replies with its result`` () =
    let ws = tmp ()
    let path = Path.Combine(ws, "resp-note.txt")
    let argsJson = sprintf """{"path":%s,"content":"RESP-WIRED"}""" (System.Text.Json.JsonSerializer.Serialize path)
    withFakeResponses [ responsesToolCall "fs_write" argsJson; responsesSay "wrote it" ] (fun baseUrl ->
        let b = mkHarnessF (responsesMind baseUrl) [ fsGrant ws ] ""
        hears b "write a note" |> ignore
        Expect.isTrue (File.Exists path) "should hold" // the flat function_call item really ran the fs tool
        Expect.equal (File.ReadAllText path) ("RESP-WIRED") "should be equal"
        Expect.contains (b.said) ("wrote it") "should contain") // and the next think (over the function_call_output) replied

let ``E2E (real adapter, fake provider): a mid-stream response.failed faults honestly, never a fabricated reply`` () =
    // the SSE opens 200 then carries an in-band failure (no usable output) — must surface as a Faulted + MindUnreachable
    // notice, never an empty/partial fabricated success (honest at the boundary).
    let failed = sse """{"type":"response.failed","response":{"error":{"message":"overloaded"}}}"""
    withFakeResponses [ failed ] (fun baseUrl ->
        let b = mkHarnessF (responsesMind baseUrl) [] ""
        let live = hears b "hi"
        Expect.isEmpty (b.said) "no words fabricated when the provider failed in-band"
        Expect.contains (b.notices) (MindUnreachable) "the in-band failure surfaces as the honest unreachable notice"
        Expect.isFalse (live.state.active) "and the loop comes to rest, not frozen")

let ``E2E (real adapter, fake provider): terminal response.incomplete commits the partial turn, not a fault`` () =
    let partial =
        sse """{"type":"response.output_text.delta","delta":"partial"}"""
        + sse """{"type":"response.incomplete","response":{"usage":{"input_tokens":11,"output_tokens":7},"incomplete_details":{"reason":"max_output_tokens"}}}"""
    withFakeResponses [ partial ] (fun baseUrl ->
        let b = mkHarnessF (responsesMind baseUrl) [] ""
        let live = hears b "hi"
        Expect.contains (b.said) ("partial") "the provider gave terminal delta text without a completed item, so the partial turn is still committed"
        Expect.isEmpty (b.notices) "response.incomplete is a terminal truncation, not provider unreachable"
        Expect.isFalse (live.state.active) "and cadence derives from the partial reply")

let ``E2E (real adapter, fake provider): response.incomplete with filtered content faults honestly`` () =
    let filtered =
        sse """{"type":"response.output_text.delta","delta":"partial"}"""
        + sse """{"type":"response.incomplete","response":{"usage":{"input_tokens":11,"output_tokens":7},"incomplete_details":{"reason":"content_filter"}}}"""
    withFakeResponses [ filtered ] (fun baseUrl ->
        let b = mkHarnessF (responsesMind baseUrl) [] ""
        let live = hears b "hi"
        Expect.isEmpty (b.said) "filtered partial output is not committed as a model turn"
        Expect.contains (b.notices) (MindUnreachable) "content-filtered incomplete output faults at the boundary"
        Expect.isFalse (live.state.active) "and the loop comes to rest after the boundary fault")

let ``E2E (real adapter, fake provider): incomplete Responses tool-call stream faults honestly`` () =
    let partialTool =
        sse """{"type":"response.output_item.added","item":{"type":"function_call","call_id":"call_1","name":"fs_write"}}"""
        + sse """{"type":"response.function_call_arguments.delta","delta":"{\"path\""}"""
        + sse """{"type":"response.incomplete","response":{"usage":{"input_tokens":11,"output_tokens":7},"incomplete_details":{"reason":"max_output_tokens"}}}"""
    withFakeResponses [ partialTool ] (fun baseUrl ->
        let b = mkHarnessF (responsesMind baseUrl) [] ""
        let live = hears b "write a note"
        Expect.isEmpty (b.said) "an incomplete tool call is not treated as silent rest"
        Expect.contains (b.notices) (MindUnreachable) "the incomplete tool-call stream faults at the boundary"
        Expect.isFalse (live.state.active) "and the loop comes to rest after the boundary fault")

let ``E2E (real adapter, fake provider): the Responses reasoning path replays the encrypted reasoning item across a tool call`` () =
    let ws = tmp ()
    let path = Path.Combine(ws, "reason-note.txt")
    let argsJson = sprintf """{"path":%s,"content":"REASONED"}""" (System.Text.Json.JsonSerializer.Serialize path)
    // 1st think (SSE): a reasoning item (encrypted_content) + a function_call, both as output_item.done; 2nd think: a plain reply
    let r1 =
        sse (sprintf """{"type":"response.output_item.done","item":{"type":"reasoning","id":"rs_9","summary":[],"encrypted_content":"ENCRT-XYZ"}}""")
        + sse (sprintf """{"type":"response.output_item.done","item":{"type":"function_call","call_id":"call_1","name":"fs_write","arguments":%s}}""" (jstr argsJson))
        + sse """{"type":"response.completed","response":{}}"""
    withFakeResponsesCapturing [ r1; responsesSay "done reasoning" ] (fun baseUrl captured ->
        let b = mkHarnessF (responsesReasoningMind baseUrl) [ fsGrant ws ] ""
        hears b "write a note" |> ignore
        Expect.isTrue (File.Exists path) "the function_call ran the fs tool"
        Expect.contains (b.said) ("done reasoning") "the model replied after the tool result"
        // the CONTINUATION request (after the tool result) must replay the encrypted reasoning item — a store:false
        // reasoning continuation needs it (the API requires the reasoning item that preceded the function_call)
        Expect.isTrue (captured.Count >= 2) "two requests were made (initial + continuation)"
        Expect.stringContains (captured.[captured.Count - 1]) ("ENCRT-XYZ") "the continuation replays the encrypted reasoning item"
        Expect.stringContains (captured.[captured.Count - 1]) ("reasoning.encrypted_content") "...and still requests encrypted reasoning on the continuation")

let ``E2E (real adapter, fake provider): fromConfig routes openai-responses to the Responses API path`` () =
    withEnv "GALATEA_E2E_RESP_KEY" "sk-test" (fun () ->
        withFakeResponses [ responsesSay "routed through Responses" ] (fun baseUrl ->
            // the full config → dispatch → responses provider → wire path (fromConfig recognizes the openai-responses active)
            let cfg = Config.parse (sprintf """{"mind":{"active":"openai-responses","providers":{"openai-responses":{"model":"m","baseUrl":%s,"keyEnv":"GALATEA_E2E_RESP_KEY","contextWindow":200000}}}}""" (jstr baseUrl))
            let b = mkHarnessF (fun blobs stream usage -> MindAdapter.fromConfig blobs stream usage cfg) [] ""
            hears b "hi" |> ignore
            Expect.contains (b.said) ("routed through Responses") "fromConfig selected the Responses provider and the full wire path ran"))

let ``E2E (real adapter, fake provider): fromConfig routes by explicit provider kind, not profile name`` () =
    withEnv "GALATEA_E2E_RESP_KEY" "sk-test" (fun () ->
        withFakeResponses [ responsesSay "routed by kind" ] (fun baseUrl ->
            let cfg = Config.parse (sprintf """{"mind":{"active":"fast","providers":{"fast":{"kind":"openai-responses","model":"m","baseUrl":%s,"keyEnv":"GALATEA_E2E_RESP_KEY","contextWindow":200000}}}}""" (jstr baseUrl))
            let b = mkHarnessF (fun blobs stream usage -> MindAdapter.fromConfig blobs stream usage cfg) [] ""
            hears b "hi" |> ignore
            Expect.contains (b.said) ("routed by kind") "fromConfig selected the Responses provider from kind while active remained a profile name"))

let ``E2E (real adapter, fake provider): fromConfig refuses OpenAI-compatible profiles without a context window`` () =
    withEnv "GALATEA_E2E_RESP_KEY" "sk-test" (fun () ->
        withFakeProvider """{"id":"m"}""" [] (fun baseUrl ->
            let cfg = Config.parse (sprintf """{"mind":{"active":"fast","providers":{"fast":{"kind":"openai-responses","model":"m","baseUrl":%s,"keyEnv":"GALATEA_E2E_RESP_KEY","maxTokens":1024}}}}""" (jstr baseUrl))
            let b = mkHarnessF (fun blobs stream usage -> MindAdapter.fromConfig blobs stream usage cfg) [] ""
            hears b "hi" |> ignore
            Expect.isTrue (b.said |> Seq.exists (fun s -> s.Contains "stub mind")) "fromConfig shares production resolver gating"
            Expect.isEmpty (b.streamed) "the stub does not stream provider deltas"
            Expect.isEmpty (b.usage) "the stub does not report provider usage"))

let ``E2E (real adapter, fake provider): resolve applies production discovery and gating`` () =
    withEnv "GALATEA_E2E_RESOLVE_KEY" "sk-test" (fun () ->
        withFakeProvider """{"id":"m"}""" [] (fun baseUrl ->
            let cfg = Config.parse (sprintf """{"mind":{"active":"fast","providers":{"fast":{"kind":"openai-responses","model":"m","baseUrl":%s,"keyEnv":"GALATEA_E2E_RESOLVE_KEY","maxTokens":1024}}}}""" (jstr baseUrl))
            let resolved = MindAdapter.resolve cfg
            Expect.equal resolved.activeKindName (Some "openai-responses") "kind still selects the wire dialect"
            Expect.isTrue (resolved.known && resolved.keyed) "the profile is recognized and keyed"
            Expect.isFalse resolved.canThink "production startup refuses OpenAI-compatible profiles without a contextWindow"
            Expect.isNone resolved.contextTarget "the fake OpenAI models endpoint reports no input window")
        withFakeProvider """{"max_input_tokens":200000,"max_tokens":4096}""" [] (fun baseUrl ->
            let cfg = Config.parse (sprintf """{"mind":{"active":"claude-work","providers":{"claude-work":{"kind":"anthropic","model":"m","baseUrl":%s,"keyEnv":"GALATEA_E2E_RESOLVE_KEY"}}}}""" (jstr baseUrl))
            let resolved = MindAdapter.resolve cfg
            let provider = Config.activeProvider resolved.effectiveCfg |> Option.get
            Expect.equal resolved.activeKindName (Some "anthropic") "kind selects Anthropic even when the profile has a custom name"
            Expect.equal resolved.contextTarget (Some 190000) "discovery applies the same 5 percent input-window margin as Program startup"
            Expect.equal provider.contextWindow (Some 190000) "the effective config carries the discovered input window"
            Expect.equal provider.maxTokens (Some 4096) "the effective config carries the discovered Anthropic output cap"
            Expect.isTrue resolved.canThink "the discovered Anthropic config can think"))

let ``E2E (real adapter, fake provider): the Anthropic SSE stream greets back and surfaces text deltas live`` () =
    withFakeAnthropic [ anthropicSay "hello from Anthropic" ] (fun baseUrl ->
        let b = mkHarnessF (anthropicMind baseUrl) [] ""
        hears b "hi" |> ignore
        Expect.contains (b.said) ("hello from Anthropic") "the assembled reply surfaces" // anthropicStreamReply assembled the content_block deltas
        Expect.isTrue (b.streamed |> Seq.exists (fun d -> d.Contains "hello from Anthropic")) "the text_delta surfaced live through faces.stream"
        Expect.contains (b.usage) ("in=11 out=7") "message_start + message_delta usage was reported for status")

let ``E2E (real adapter, fake provider): the Anthropic SSE stream assembles a native tool_use, then replies`` () =
    let ws = tmp ()
    let path = Path.Combine(ws, "anthro-note.txt")
    let argsJson = sprintf """{"path":%s,"content":"ANTHRO"}""" (System.Text.Json.JsonSerializer.Serialize path)
    withFakeAnthropic [ anthropicToolUse "fs_write" argsJson; anthropicSay "wrote it" ] (fun baseUrl ->
        let b = mkHarnessF (anthropicMind baseUrl) [ fsGrant ws ] ""
        hears b "write a note" |> ignore
        Expect.isTrue (File.Exists path) "the assembled tool_use (input_json_delta) ran the fs tool"
        Expect.equal (File.ReadAllText path) ("ANTHRO") "should be equal"
        Expect.contains (b.said) ("wrote it") "and the next think (over the tool result) replied")

let ``E2E (real adapter, fake provider): an Anthropic classifier refusal (stop_reason) faults honestly, never a silent rest`` () =
    // HTTP 200, a partial may stream, then delta.stop_reason="refusal": the streamed partial is DISCARDED and the turn
    // surfaces as a Faulted + MindUnreachable notice — never a silent empty rest that would hide the decline.
    let refusal =
        sse """{"type":"message_start","message":{"usage":{"input_tokens":11}}}"""
        + sse """{"type":"content_block_start","index":0,"content_block":{"type":"text"}}"""
        + sse (sprintf """{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":%s}}""" (jstr "I cannot"))
        + sse """{"type":"content_block_stop","index":0}"""
        + sse """{"type":"message_delta","delta":{"stop_reason":"refusal"},"usage":{"output_tokens":3}}"""
        + sse """{"type":"message_stop"}"""
    withFakeAnthropic [ refusal ] (fun baseUrl ->
        let b = mkHarnessF (anthropicMind baseUrl) [] ""
        let live = hears b "do something disallowed"
        Expect.isEmpty (b.said) "the streamed partial is discarded — no reply is fabricated for a classifier refusal"
        Expect.contains (b.notices) (MindUnreachable) "a refusal surfaces as the honest unreachable notice, not an empty rest"
        Expect.isFalse (live.state.active) "and the loop comes to rest, not frozen")

let ``E2E (real adapter, fake provider): a mid-stream Anthropic error event faults honestly, never a fabricated reply`` () =
    // the SSE opens 200 then carries an in-band `error` event (e.g. overloaded) — must surface as a Faulted, never a
    // silently-swallowed empty/partial reply (the Anthropic path now follows the boundary the Responses path already did).
    let errored =
        sse """{"type":"message_start","message":{"usage":{"input_tokens":11}}}"""
        + sse """{"type":"error","error":{"type":"overloaded_error","message":"overloaded"}}"""
    withFakeAnthropic [ errored ] (fun baseUrl ->
        let b = mkHarnessF (anthropicMind baseUrl) [] ""
        let live = hears b "hi"
        Expect.isEmpty (b.said) "no words fabricated when the Anthropic stream carries an in-band error"
        Expect.contains (b.notices) (MindUnreachable) "the in-band error surfaces as the honest unreachable notice"
        Expect.isFalse (live.state.active) "and the loop comes to rest, not frozen")

let ``E2E (real adapter, fake provider): a momentary 503 is retried within the budget, then succeeds`` () =
    // the provider 503s once (a brief overload), then returns the real reply: sendWithRetry must ABSORB the blip and
    // recover — the reply is produced, no fabricated fault. Proves in-think retry rides out a momentary transient.
    withFlakyProvider 1 (anthropicSay "recovered after a blip") (fun baseUrl ->
        let b = mkHarnessF (anthropicMind baseUrl) [] ""
        hears b "hi" |> ignore
        Expect.contains (b.said) ("recovered after a blip") "the transient 503 was retried within budget and the reply came through")

let ``E2E (real adapter, fake provider): the API key is re-resolved per request (uses rotation), not captured once`` () =
    // the key thunk returns a fresh value each call; two turns must carry DIFFERENT keys on the wire — proving the adapter
    // re-reads the key per request (a key rotated in the env takes effect without a restart), never captures it once.
    let auths = ResizeArray<string>()
    let n = ref 0
    withAuthCapturingAnthropic auths (fun baseUrl ->
        let rotatingKey () = incr n; sprintf "rotating-key-%d" n.Value // simulate env var rotation between requests
        let b = mkHarnessF (fun blobs stream usage -> MindAdapter.anthropic "test-model" baseUrl rotatingKey blobs 1024 None stream usage) [] ""
        hears b "one" |> ignore
        hears b "two" |> ignore)
    Expect.isTrue (auths.Count >= 2) "two requests were made"
    Expect.stringContains (auths.[0]) "rotating-key-" "the Authorization header carried the thunk's value"
    Expect.notEqual (auths.[0]) (auths.[1]) "the key was re-resolved per request (rotation takes effect), not captured once"

let private ctxOverflow = """{"type":"error","error":{"type":"invalid_request_error","message":"prompt is too long: 250000 tokens > 200000 maximum"}}"""

let ``E2E (real adapter, fake provider): a context-overflow 400 drops the oldest turns and re-thinks`` () =
    // think 1 (200) grows the tail; think 2 hits a context-overflow 400 → the loop drops the oldest turns and re-thinks
    // (request 3) on a smaller tail, which succeeds. Proves the runtime recovers from an overflow (the char budget can't
    // predict token cost) instead of faulting forever.
    withScriptedProvider [ (200, anthropicSay "ok"); (400, ctxOverflow); (200, anthropicSay "fits now") ] (anthropicSay "extra") (fun baseUrl ->
        let b = mkHarnessF (anthropicMind baseUrl) [] ""
        hears b "one" |> ignore             // request 1 → 200 "ok" (tail: one, ok)
        let live = hears b "two"            // request 2 → 400 overflow → drop oldest, re-think → request 3 → 200 "fits now"
        Expect.contains (b.said) ("fits now") "the runtime recovered from the context overflow by re-thinking on a smaller tail"
        Expect.isFalse (live.state.active) "and came to rest, not stuck faulting")

let ``E2E (real adapter, fake provider): a context overflow the newest turn can't fit faults honestly (bounded, no infinite shrink)`` () =
    // a single-turn tail that overflows can't be shrunk below the newest turn → the loop stops shrinking and faults
    // honestly (never an infinite drop-and-retry), surfaced as the unreachable notice, never a fabricated reply.
    withScriptedProvider [ (400, ctxOverflow) ] ctxOverflow (fun baseUrl ->
        let b = mkHarnessF (anthropicMind baseUrl) [] ""
        let live = hears b "hi"             // 1 turn → overflow → can't drop below 1 → honest Faulted
        Expect.isEmpty (b.said) "no fabricated reply when even the minimal tail overflows"
        Expect.contains (b.notices) (MindUnreachable) "an unshrinkable overflow surfaces honestly"
        Expect.isFalse (live.state.active) "and the loop comes to rest, not looping forever")

let ``E2E (real adapter, fake provider): a content-less completed stream is a silent rest, not a fault`` () =
    // A complete provider turn with no text and no tool call is the native expression of rest: the model chose no act and
    // no words. In-band provider errors/refusals still fault elsewhere; a clean message_stop is not one.
    let empty =
        sse """{"type":"message_start","message":{"usage":{"input_tokens":5}}}"""
        + sse """{"type":"message_delta","usage":{"output_tokens":0}}"""
        + sse """{"type":"message_stop"}"""
    withFakeAnthropic [ empty ] (fun baseUrl ->
        let b = mkHarnessF (anthropicMind baseUrl) [] ""
        let live = hears b "hi"
        Expect.isEmpty (b.said) "no words are fabricated"
        Expect.isEmpty (b.notices) "a clean silent rest is not a provider fault"
        Expect.isFalse (live.state.active) "and the loop comes to rest, not stuck")

let ``E2E (real adapter, fake provider): content-less completed Chat and Responses streams are silent rest`` () =
    withFakeOpenAi [ chatDone ] (fun baseUrl ->
        let b = mkHarnessF (openAiMind baseUrl) [] ""
        let live = hears b "hi"
        Expect.isEmpty (b.said) "Chat: no words are fabricated"
        Expect.isEmpty (b.notices) "Chat: a clean [DONE] rest is not a provider fault"
        Expect.isFalse (live.state.active) "Chat: the loop comes to rest")
    withFakeResponses [ sse """{"type":"response.completed","response":{}}""" ] (fun baseUrl ->
        let b = mkHarnessF (responsesMind baseUrl) [] ""
        let live = hears b "hi"
        Expect.isEmpty (b.said) "Responses: no words are fabricated"
        Expect.isEmpty (b.notices) "Responses: a clean response.completed rest is not a provider fault"
        Expect.isFalse (live.state.active) "Responses: the loop comes to rest")

let ``E2E (real adapter, fake provider): streams without terminal completion fault honestly, never silent-rest`` () =
    let chatPartial = sse """{"choices":[{"delta":{"content":"partial"}}]}"""
    withFakeOpenAi [ chatPartial ] (fun baseUrl ->
        let b = mkHarnessF (openAiMind baseUrl) [] ""
        let live = hears b "hi"
        Expect.isEmpty (b.said) "Chat: an unterminated stream is not committed as speech"
        Expect.contains (b.notices) (MindUnreachable) "Chat: missing [DONE] faults at the boundary"
        Expect.isFalse (live.state.active) "Chat: the loop stops instead of treating EOF as rest")
    let responsesPartial =
        sse """{"type":"response.output_item.done","item":{"type":"message","role":"assistant","content":[{"type":"output_text","text":"partial"}]}}"""
    withFakeResponses [ responsesPartial ] (fun baseUrl ->
        let b = mkHarnessF (responsesMind baseUrl) [] ""
        let live = hears b "hi"
        Expect.isEmpty (b.said) "Responses: an unterminated stream is not committed as speech"
        Expect.contains (b.notices) (MindUnreachable) "Responses: missing response.completed faults at the boundary"
        Expect.isFalse (live.state.active) "Responses: the loop stops instead of treating EOF as rest")
    let anthropicPartial = sse """{"type":"message_start","message":{"usage":{"input_tokens":5}}}"""
    withFakeAnthropic [ anthropicPartial ] (fun baseUrl ->
        let b = mkHarnessF (anthropicMind baseUrl) [] ""
        let live = hears b "hi"
        Expect.isEmpty (b.said) "Anthropic: an unterminated stream is not committed as speech"
        Expect.contains (b.notices) (MindUnreachable) "Anthropic: missing message_stop faults at the boundary"
        Expect.isFalse (live.state.active) "Anthropic: the loop stops instead of treating EOF as rest")

let ``E2E (real adapter, fake provider): Anthropic message_start then message_stop without message_delta faults`` () =
    let terminalOnly =
        sse """{"type":"message_start","message":{"usage":{"input_tokens":5}}}"""
        + sse """{"type":"message_stop"}"""
    withFakeAnthropic [ terminalOnly ] (fun baseUrl ->
        let b = mkHarnessF (anthropicMind baseUrl) [] ""
        let live = hears b "hi"
        Expect.isEmpty (b.said) "a stream missing the required message_delta is not committed as a silent reply"
        Expect.contains (b.notices) (MindUnreachable) "the incomplete Anthropic stream faults at the boundary"
        Expect.isFalse (live.state.active) "the loop stops after the boundary fault")

let ``E2E (real adapter, fake provider): malformed terminal tool-call streams fault honestly`` () =
    let chatToolWithoutName =
        sse """{"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":"{}"}}]}}]}"""
        + chatDone
    withFakeOpenAi [ chatToolWithoutName ] (fun baseUrl ->
        let b = mkHarnessF (openAiMind baseUrl) [] ""
        let live = hears b "call a tool"
        Expect.isEmpty (b.said) "Chat: a malformed tool call is not treated as silent rest"
        Expect.contains (b.notices) (MindUnreachable) "Chat: malformed terminal tool-call stream faults"
        Expect.isFalse (live.state.active) "Chat: the loop stops after the boundary fault")
    let responsesToolWithoutName =
        sse """{"type":"response.output_item.done","item":{"type":"function_call","call_id":"call_1","arguments":"{}"}}"""
        + sse """{"type":"response.completed","response":{}}"""
    withFakeResponses [ responsesToolWithoutName ] (fun baseUrl ->
        let b = mkHarnessF (responsesMind baseUrl) [] ""
        let live = hears b "call a tool"
        Expect.isEmpty (b.said) "Responses: a malformed tool call is not treated as silent rest"
        Expect.contains (b.notices) (MindUnreachable) "Responses: malformed terminal tool-call stream faults"
        Expect.isFalse (live.state.active) "Responses: the loop stops after the boundary fault")
    let anthropicArgsWithoutToolStart =
        sse """{"type":"message_start","message":{"usage":{"input_tokens":5}}}"""
        + sse """{"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"{}"}}"""
        + sse """{"type":"message_delta","usage":{"output_tokens":1}}"""
        + sse """{"type":"message_stop"}"""
    withFakeAnthropic [ anthropicArgsWithoutToolStart ] (fun baseUrl ->
        let b = mkHarnessF (anthropicMind baseUrl) [] ""
        let live = hears b "call a tool"
        Expect.isEmpty (b.said) "Anthropic: tool args without a tool_use block are not treated as silent rest"
        Expect.contains (b.notices) (MindUnreachable) "Anthropic: malformed terminal tool-call stream faults"
        Expect.isFalse (live.state.active) "Anthropic: the loop stops after the boundary fault")

let ``E2E (real adapter, fake provider): malformed SSE data faults honestly even if a terminal event follows`` () =
    let garbledThenStop = sse "{not-json}" + sse """{"type":"message_stop"}"""
    withFakeAnthropic [ garbledThenStop ] (fun baseUrl ->
        let b = mkHarnessF (anthropicMind baseUrl) [] ""
        let live = hears b "hi"
        Expect.isEmpty (b.said) "malformed provider data is not committed as a silent reply"
        Expect.contains (b.notices) (MindUnreachable) "malformed data faults honestly"
        Expect.isFalse (live.state.active) "the loop stops after the boundary fault")

let ``E2E (real adapter, fake provider): OpenAI Chat refusal is speech; content-filter still faults`` () =
    let refusal = sse """{"choices":[{"delta":{"refusal":"I cannot comply."}}]}""" + chatDone
    withFakeOpenAi [ refusal ] (fun baseUrl ->
        let b = mkHarnessF (openAiMind baseUrl) [] ""
        let live = hears b "hi"
        Expect.contains (b.said) "I cannot comply." "Chat refusal is model text, so it is surfaced as speech"
        Expect.isEmpty (b.notices) "Chat refusal text is not a provider fault"
        Expect.isFalse (live.state.active) "the loop comes to rest after the model reply")
    let filtered = sse """{"choices":[{"delta":{},"finish_reason":"content_filter"}]}""" + chatDone
    withFakeOpenAi [ filtered ] (fun baseUrl ->
        let b = mkHarnessF (openAiMind baseUrl) [] ""
        let live = hears b "hi"
        Expect.isEmpty (b.said) "filtered content is not treated as a silent reply"
        Expect.contains (b.notices) (MindUnreachable) "content_filter faults honestly at the boundary"
        Expect.isFalse (live.state.active) "the loop stops after the content-filter fault")

let ``E2E (real adapter, fake provider): Responses refusal streams are surfaced as model speech`` () =
    let refusal =
        sse """{"type":"response.refusal.delta","delta":"I cannot"}"""
        + sse """{"type":"response.refusal.done","refusal":"I cannot comply."}"""
        + sse """{"type":"response.completed","response":{}}"""
    withFakeResponses [ refusal ] (fun baseUrl ->
        let b = mkHarnessF (responsesMind baseUrl) [] ""
        let live = hears b "hi"
        Expect.contains (b.said) "I cannot comply." "Responses refusal text is model output, so it is surfaced as speech"
        Expect.isEmpty (b.notices) "Responses refusal text is not a provider fault"
        Expect.isFalse (live.state.active) "the loop comes to rest after the model reply")

// ---------------- LIVE (opt-in): the ACTUAL rented LLM ----------------
// SKIPPED unless you opt in: set GALATEA_E2E_LLM=1 and GALATEA_E2E_CONFIG=<ABSOLUTE path to galatea.config.json> (the
// test runner's cwd is the test bin dir, so give an absolute path) whose active provider's key env var is set — exactly
// the config used to run the runtime. They cost real tokens and are non-deterministic, so the assertions are BEHAVIOURAL
// (a reply was produced; the file got written; the fact was recalled), never exact wording. The key is read only from its env
// var, never printed. Run e.g.:
//   GALATEA_E2E_LLM=1 GALATEA_E2E_CONFIG="$PWD/galatea.config.json" ANTHROPIC_API_KEY=... \
//     dotnet test tests/Galatea.App.Tests --filter "FullyQualifiedName~LIVE"

let private liveCfg () : MindConfig option =
    if String.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable "GALATEA_E2E_LLM") then
        None
    else
        let path =
            match Environment.GetEnvironmentVariable "GALATEA_E2E_CONFIG" with
            | null | "" -> Path.Combine(Directory.GetCurrentDirectory(), "galatea.config.json")
            | p -> p
        if not (File.Exists path) then
            failwithf "LIVE e2e config not found: %s" path
        else
            let cfg = Config.load path
            let resolved = MindAdapter.resolve cfg
            if resolved.canThink then
                Some resolved.effectiveCfg
            else
                failwithf "LIVE e2e config resolved to the stub: active=%s kind=%A keyed=%b contextTarget=%A maxTokens=%A" cfg.active resolved.activeKindName resolved.keyed resolved.contextTarget resolved.effMaxTokens

let private liveHarness cfg grants skills = mkHarnessF (fun blobs stream usage -> MindAdapter.fromConfig blobs stream usage cfg) grants skills
// Honest skip: report the live tests as Ignored (Expecto's skiptest), not a silent pass, when not opted in.
let private noteSkipped () = skiptest "LIVE e2e — set GALATEA_E2E_LLM=1 + GALATEA_E2E_CONFIG=<abs path> with the provider key env var set"

let ``LIVE (opt-in): the model produces a spoken reply to a greeting`` () =
    match liveCfg () with
    | None -> noteSkipped ()
    | Some cfg ->
        let b = liveHarness cfg [] ""
        hears b "Hello — please greet me back in one short sentence." |> ignore
        Expect.isNonEmpty (b.said) "should be non-empty" // the real model actually produced words

let ``LIVE (opt-in): the models endpoint discovers the window (Anthropic) or honestly reports none (OpenAI)`` () =
    match liveCfg () with
    | None -> noteSkipped ()
    | Some cfg ->
        let p = Config.activeProvider cfg |> Option.get
        let key = Config.resolveKey p |> Option.defaultValue ""
        let kindName = MindAdapter.activeKindName cfg |> Option.defaultValue cfg.active
        let baseUrl = p.baseUrl |> Option.defaultValue (MindAdapter.defaultBaseUrl kindName)
        let (maxIn, maxOut) = (MindAdapter.discoverModel kindName baseUrl key p.model).Result
        match kindName with
        | "anthropic" ->
            // Anthropic GET /v1/models/{id} reports max_input_tokens (the input window) AND max_tokens (the output cap)
            Expect.isTrue (maxIn |> Option.exists (fun w -> w >= 100000)) "anthropic discovery yields a real, large input window"
            Expect.isSome maxOut "anthropic discovery yields the output cap (so maxTokens need not be hand-set)"
        | _ ->
            // OpenAI's /v1/models/{id} reports neither, so discovery is honestly empty — there the owner must set contextWindow
            Expect.isNone maxIn "openai discovery yields no window (the owner must set contextWindow explicitly)"

let ``LIVE (opt-in): the model writes a file when asked, using the fs tool`` () =
    match liveCfg () with
    | None -> noteSkipped ()
    | Some cfg ->
        let ws = tmp ()
        let path = Path.Combine(ws, "live-note.txt")
        let b = liveHarness cfg [ fsGrant ws ] ""
        hears b (sprintf "Use your fs_write tool to write exactly the word BANANA into the file at %s, then tell me it's done." path) |> ignore
        Expect.isTrue (File.Exists path) ("the model should have written the file via fs_write")
        Expect.stringContains (File.ReadAllText path) ("BANANA") "should contain"

let ``LIVE (opt-in): the model remembers a fact and recalls it on a later turn`` () =
    match liveCfg () with
    | None -> noteSkipped ()
    | Some cfg ->
        let b = liveHarness cfg [] ""
        hears b "Please remember this for later: my favorite number is 42. Just acknowledge briefly." |> ignore
        hears b "What is my favorite number? Use your recall tool if you need to." |> ignore
        Expect.stringContains (String.concat " " (List.ofSeq b.said)) ("42") "should contain"

let ``LIVE (opt-in): the model keeps the conversation thread across turns`` () =
    match liveCfg () with
    | None -> noteSkipped ()
    | Some cfg ->
        let b = liveHarness cfg [] ""
        hears b "My name is Kai. Please remember it for this conversation." |> ignore
        hears b "What is my name?" |> ignore
        Expect.stringContains (String.concat " " (List.ofSeq b.said)) ("Kai") "should contain"

let ``LIVE (opt-in): prompt caching is wired — a later turn READS the cached prefix`` () =
    match liveCfg () with
    | None -> noteSkipped ()
    | Some cfg when MindAdapter.activeKindName cfg <> Some "anthropic" ->
        // A cache READ hit is deterministic only on Anthropic, whose cache_control breakpoints Galatea sets EXPLICITLY
        // (the thing under test). OpenAI prefix caching is automatic + best-effort and won't reliably hit on a short run,
        // so asserting it here would be flaky — the OpenAI request correctness (prompt_cache_key) is covered elsewhere.
        skiptest "prompt-cache READ hit is verified on Anthropic (explicit cache_control breakpoints); OpenAI prefix caching is automatic/best-effort"
    | Some cfg ->
        // Two turns over a STABLE prefix (tools + system frame, byte-identical each turn): turn 1 writes the cache, a
        // later turn reads it. Proves the cache_control breakpoints actually produce hits on the real wire — not just
        // that the field is on the request. The real tool catalog + frame clears the model's minimum cacheable size.
        let b = liveHarness cfg [] ""
        hears b "Hello. Please reply in one short sentence." |> ignore
        hears b "Thanks. Please reply in one short sentence." |> ignore
        let usage = String.concat " | " (List.ofSeq b.usage)
        Expect.stringContains usage "cache_read=" (sprintf "a later turn must READ the cached prefix (prompt caching wired) — usage seen: [%s]" usage)

// ---------------- MCP: the project's OWN Claude Code server, mounted through the REAL client ----------------
// These spawn the real mcp/Galatea.Mcp.ClaudeCode server process and drive it through the production Mcp.mount client
// over real stdio. The deterministic e2e points the server at a FAKE `claude` (a tiny script) so it runs in CI without
// quota or login; the live one uses the REAL `claude` (opt-in). Both share GALATEA_CLAUDE_BIN (process-global), so the
// two cases run in one sequenced group to avoid racing on it.

let rec private findUp (start: string) (marker: string) : string option =
    if String.IsNullOrEmpty start then None
    elif File.Exists(Path.Combine(start, marker)) then Some start
    else
        let parent = Path.GetDirectoryName start
        if isNull parent || parent = start then None else findUp parent marker

// The built server DLL (the slnx builds it alongside the suite). None → not built → the test skips honestly.
let private claudeServerDll () : string option =
    findUp (AppContext.BaseDirectory) "galatea.slnx"
    |> Option.bind (fun root ->
        // search ONLY the bin/ output, and skip ref assemblies (obj/.../ref|refint) — a reference assembly is
        // metadata-only and `dotnet` can't run it, which would silently hang the handshake.
        let bin = Path.Combine(root, "mcp", "Galatea.Mcp.ClaudeCode", "bin")
        if Directory.Exists bin then
            Directory.GetFiles(bin, "Galatea.Mcp.ClaudeCode.dll", SearchOption.AllDirectories)
            |> Array.filter (fun p -> let s = p.Replace('\\', '/') in not (s.Contains "/ref/") && not (s.Contains "/refint/"))
            |> Array.tryHead
        else
            None)

// A fake `claude` (created once): emits a `--output-format json` result object so the e2e is deterministic and spends
// no real quota. echoes the prompt, threads --resume, and fails (is_error + exit 1) on the prompt "FAIL". Unix-only.
let private fakeClaude =
    lazy
        (let path = Path.Combine(tmp (), "fake-claude.sh")
         File.WriteAllText(
             path,
             """#!/usr/bin/env bash
prompt="${@: -1}"
resume=""; prev=""
for a in "$@"; do [ "$prev" = "--resume" ] && resume="$a"; prev="$a"; done
if [ "$prompt" = "FAIL" ]; then printf '{"type":"result","is_error":true,"result":"simulated failure","session_id":"S-FAIL"}\n'; exit 1; fi
sid="S-NEW"; note=""
[ -n "$resume" ] && { sid="$resume"; note=" (resumed)"; }
printf '{"type":"result","is_error":false,"result":"echo:%s%s","session_id":"%s"}\n' "$prompt" "$note" "$sid"
"""
         )
         File.SetUnixFileMode(
             path,
             UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute ||| UnixFileMode.GroupRead ||| UnixFileMode.OtherRead
         )
         path)

// Mount the built claude server subprocess through the real Mcp client (prefix "cc"). fakeBin → the deterministic
// fake claude; None → the real `claude`. ROOT-CAUSE TIMEOUT FIX: the server's own per-call bound
// (GALATEA_CLAUDE_TIMEOUT_SECONDS) is set STRICTLY BELOW the client's patience (callTimeoutSec), so the server always
// returns a result — a success, or an honest "timed out" isError — BEFORE the client would evict the call. The earlier
// 120s error was exactly a client eviction firing while the server was still working (client 120s < server 600s).
let private mountClaude (fakeBin: string option) (callTimeoutSec: float) : (Mcp.Entry list * Mcp.Client) option =
    match claudeServerDll () with
    | None -> None
    | Some dll ->
        Environment.SetEnvironmentVariable("GALATEA_CLAUDE_BIN", (match fakeBin with Some p -> p | None -> null))
        Environment.SetEnvironmentVariable("GALATEA_CLAUDE_TIMEOUT_SECONDS", string (max 30 (int callTimeoutSec - 60)))
        (Mcp.mount (FileBlobs.create (tmp ())) "cc" (TimeSpan.FromSeconds 60.0) (TimeSpan.FromSeconds callTimeoutSec) (Mcp.stdioTransport "dotnet" [ dll ]))
            .Result

// Mount the Codex CLI's OWN MCP server (`codex mcp-server`, prefix "cx"). None if codex isn't installed / handshake fails.
let private mountCodex (callTimeoutSec: float) : (Mcp.Entry list * Mcp.Client) option =
    (Mcp.mount (FileBlobs.create (tmp ())) "cx" (TimeSpan.FromSeconds 60.0) (TimeSpan.FromSeconds callTimeoutSec) (Mcp.stdioTransport "codex" [ "mcp-server" ]))
        .Result

let private agentsOptIn () = Environment.GetEnvironmentVariable "GALATEA_E2E_AGENTS" = "1"

// Clear the process-global env vars mountClaude sets, so they don't outlive a test (the claude/codex tests are
// sequenced, so this is hygiene rather than a correctness requirement).
let private clearClaudeEnv () =
    Environment.SetEnvironmentVariable("GALATEA_CLAUDE_BIN", null)
    Environment.SetEnvironmentVariable("GALATEA_CLAUDE_TIMEOUT_SECONDS", null)

let private rx (pat: string) (s: string) : string option =
    let m = System.Text.RegularExpressions.Regex.Match(s, pat)
    if m.Success then Some m.Groups.[1].Value else None

let private toolNames (entries: Mcp.Entry list) =
    (ToolRegistry.create (Map.ofList entries)).catalog().tools |> List.map (fun s -> s.tool)

let private callText (entries: Mcp.Entry list) (tool: string) (argsJson: string) : string =
    match ((ToolRegistry.create (Map.ofList entries)).invoke { tool = ToolRef tool; args = Args argsJson }).Result with
    | Returned ps -> Format.partsText ps
    | Refused e -> "REFUSED: " + e

let ``E2E (MCP): the real client mounts the Claude Code server subprocess and round-trips claude / failure / claude_reply`` () =
    match mountClaude (Some(fakeClaude.Force())) 120.0 with
    | None -> skiptest "mcp/Galatea.Mcp.ClaudeCode not built — build the full slnx"
    | Some (entries, client) ->
        try
            let names = toolNames entries
            Expect.contains names (ToolRef "cc.claude") "the claude tool should be listed (namespaced under the mount prefix)"
            Expect.contains names (ToolRef "cc.claude_reply") "the claude_reply tool should be listed"
            // the server-advertised inputSchema flows through the real client into the catalog (not discarded → not accept-any)
            let claudeSchema = entries |> List.pick (fun (n, (s, _)) -> if n = "cc.claude" then Some s.schema else None)
            Expect.isSome claudeSchema "the MCP server's advertised inputSchema is captured onto the tool"
            Expect.stringContains (Option.defaultValue "" claudeSchema) "prompt" "the captured schema carries the server's declared parameter"
            Expect.stringContains (Option.defaultValue "" claudeSchema) "required" "and its required-fields constraint (proving it is the real schema, not accept-any)"
            // success: the prompt reaches claude over the real wire and its answer + a session id come back
            let ok = callText entries "cc.claude" "{\"prompt\":\"hello\"}"
            Expect.stringContains ok "echo:hello" "the prompt should round-trip to claude and its answer return"
            Expect.stringContains ok "session_id:" "a session id should come back for resuming"
            // failure: the CLI's is_error is surfaced as an honest attributed outcome (never a fabricated success)
            let bad = callText entries "cc.claude" "{\"prompt\":\"FAIL\"}"
            Expect.stringContains bad "claude failed" "a claude failure must surface honestly, not as success"
            Expect.stringContains bad "session_id: S-FAIL" "the session id is kept recoverable even on failure"
            // resume: the session id threads through to --resume
            let resumed = callText entries "cc.claude_reply" "{\"session_id\":\"S-7\",\"prompt\":\"again\"}"
            Expect.stringContains resumed "echo:again (resumed)" "claude_reply should resume the named session"
            Expect.stringContains resumed "session_id: S-7" "the resumed session id should be echoed back"
        finally
            client.dispose ()
            clearClaudeEnv ()

let ``LIVE (opt-in): the real Claude Code agent answers, resumes a session (multi-turn), and fails honestly`` () =
    if not (agentsOptIn ()) then
        skiptest "LIVE agents e2e — set GALATEA_E2E_AGENTS=1 (claude on PATH + logged in)"
    else
        match mountClaude None 240.0 with // real claude; client waits 240s, server bound ~180s → never evicts
        | None -> skiptest "mcp/Galatea.Mcp.ClaudeCode not built — build the full slnx"
        | Some (entries, client) ->
            try
                // one-shot: start a fresh session and have it hold a fact
                let first = callText entries "cc.claude" "{\"prompt\":\"Remember the word BANANA for later. Reply with exactly: OK\"}"
                Expect.isFalse (first.Contains "claude failed") "claude should answer, not fail"
                let sid = rx "session_id:\\s*([0-9a-fA-F-]+)" first
                Expect.isSome sid "a session id should come back from the first call"
                // multi-turn: resume the SAME session — it must remember BANANA
                let second =
                    callText entries "cc.claude_reply" (sprintf "{\"session_id\":\"%s\",\"prompt\":\"What word did I ask you to remember? Reply with exactly that word, nothing else.\"}" sid.Value)
                Expect.stringContains second "BANANA" "claude_reply must continue the SAME conversation (remember BANANA)"
                // failure scenario: resuming a nonexistent session is surfaced honestly, never a fabricated success
                let bad = callText entries "cc.claude_reply" "{\"session_id\":\"00000000-0000-0000-0000-000000000000\",\"prompt\":\"hi\"}"
                Expect.stringContains bad "claude failed" "resuming a nonexistent session must surface an honest failure"
            finally
                client.dispose ()
                clearClaudeEnv ()

let ``LIVE (opt-in): the real Codex agent answers and continues a thread (multi-turn)`` () =
    if not (agentsOptIn ()) then
        skiptest "LIVE agents e2e — set GALATEA_E2E_AGENTS=1 (codex on PATH + logged in)"
    else
        match mountCodex 240.0 with
        | None -> skiptest "codex not installed / mcp-server handshake failed"
        | Some (entries, client) ->
            try
                let names = toolNames entries |> List.map (fun (ToolRef n) -> n)
                Expect.contains names "cx.codex" "the codex tool should be listed"
                // derive the continuation tool name (codex-reply vs codex_reply varies by codex version) rather than hardcoding
                let replyTool = names |> List.tryFind (fun n -> n <> "cx.codex" && n.Contains "reply")
                Expect.isSome replyTool "a codex reply/continue tool should be listed"
                // one-shot: start a session; the threadId comes back in structuredContent (surfaced by the client)
                let first = callText entries "cx.codex" "{\"prompt\":\"Remember the word BANANA for later. Reply with exactly: OK\",\"approval-policy\":\"never\",\"cwd\":\"/tmp\"}"
                let tid = rx "\"threadId\"\\s*:\\s*\"([^\"]+)\"" first
                Expect.isSome tid "codex's threadId must reach the client via structuredContent (else multi-turn is impossible)"
                // multi-turn: continue the SAME thread — it must remember BANANA
                let second =
                    callText entries replyTool.Value (sprintf "{\"threadId\":\"%s\",\"prompt\":\"What word did I ask you to remember? Reply with exactly that word, nothing else.\"}" tid.Value)
                Expect.stringContains second "BANANA" "codex-reply must continue the SAME thread (remember BANANA)"
            finally
                client.dispose ()

// Guard the SHIPPED example config: it is JSONC (// comments + trailing commas), so it must parse through the real
// Config parsers. Catches any future syntax slip in the example that a build wouldn't (the file isn't compiled).
let ``E2E: the shipped galatea.config.example.json parses as JSONC`` () =
    match findUp (AppContext.BaseDirectory) "galatea.slnx" with
    | None -> skiptest "repo root not found"
    | Some root ->
        let path = Path.Combine(root, "galatea.config.example.json")
        Expect.isTrue (File.Exists path) "the example config should exist at the repo root"
        let json = File.ReadAllText path
        let cfg = Config.parse json
        Expect.equal cfg.active "anthropic" "the example's active provider parses (JSONC comments tolerated)"
        Expect.isTrue (cfg.providers.ContainsKey "anthropic") "the example's anthropic provider parses"
        for name in [ "anthropic"; "openai"; "openai-responses" ] do
            let provider = Map.find name cfg.providers
            Expect.equal provider.kind (Some name) "the example uses explicit provider kind even when profile names are legacy-compatible"
            Expect.isTrue (provider.keyEnv.StartsWith "REPLACE_WITH_") "the example uses placeholder key env names until filled in"
        Expect.isEmpty (Config.parseTools json) "the copyable example layer adds no world tools"
        Expect.equal (Config.parseMcpTimeoutSec json) 600.0 "the example's mcpTimeoutSec parses"

let tests =
    testList "Galatea.App.E2ETests" [
        testList "e2e" [
            testCase "E2E: the loop lives — a greeting drives a full turn to a reply, then rest (committed to the ledger)" ``E2E: the loop lives — a greeting drives a full turn to a reply, then rest (committed to the ledger)``
            testCase "E2E: a multi-turn conversation keeps its thread across turns" ``E2E: a multi-turn conversation keeps its thread across turns``
            testCase "E2E: the model remembers, then recalls it by keyword" ``E2E: the model remembers, then recalls it by keyword``
            testCase "E2E: recall is honestly empty when nothing matches — never fabricated" ``E2E: recall is honestly empty when nothing matches — never fabricated``
            testCase "E2E: fs round-trip — the model writes a file in the granted workspace, then reads it back" ``E2E: fs round-trip — the model writes a file in the granted workspace, then reads it back``
            unixCase "E2E: the model runs a shell command and sees its output" ``E2E: the model runs a shell command and sees its output``
            testCase "E2E: recall scope history returns the transcript (heard / said / tool results)" ``E2E: recall scope history returns the transcript (heard / said / tool results)``
            testCase "E2E: status reports the live situation (the present)" ``E2E: status reports the live situation (the present)``
            testCase "E2E: skill — the model lists the procedure-documents and reads one in" ``E2E: skill — the model lists the procedure-documents and reads one in``
            testCase "E2E: spawn — the model delegates a subtask to a child instance and uses its result" ``E2E: spawn — the model delegates a subtask to a child instance and uses its result``
            testCase "E2E: persistence — a memory and the conversation survive a restart" ``E2E: persistence — a memory and the conversation survive a restart``
            testCase "E2E: scheduled wake — the loop arms a wake and later thinks on a clock perception" ``E2E: scheduled wake — the loop arms a wake and later thinks on a clock perception``
            testCase "E2E: an unreachable mind — nothing fabricated is said; the runtime surfaces a system notice" ``E2E: an unreachable mind — nothing fabricated is said; the runtime surfaces a system notice``
            unixCase "E2E: a tool that gives no answer becomes an attributed Invoked Refused, never a fabricated success" ``E2E: a tool that gives no answer becomes an attributed Invoked Refused, never a fabricated success``
            testCase "E2E: a path outside the granted workspace is honestly refused" ``E2E: a path outside the granted workspace is honestly refused``
            testCase "E2E: an unregistered tool is refused, never fabricated" ``E2E: an unregistered tool is refused, never fabricated``
            testCase "E2E: a multimodal perception (an image) reaches the recent tail intact" ``E2E: a multimodal perception (an image) reaches the recent tail intact``
            unixCase "E2E: oversized tool output is preserved losslessly — a head + blob ref folds in, never a silent truncation" ``E2E: oversized tool output is preserved losslessly — a head + blob ref folds in, never a silent truncation``
            unixCase "E2E: several tool calls in one thought are dispatched as a joined set — all results are seen" ``E2E: several tool calls in one thought are dispatched as a joined set — all results are seen``
            testCase "E2E (production loop): the loop answers over the real inbox and rests at EOF" ``E2E (production loop): the loop answers over the real inbox and rests at EOF``
            testCase "E2E (real adapter, fake provider): the model greets back through the actual request/response path" ``E2E (real adapter, fake provider): the model greets back through the actual request/response path``
            testCase "E2E (real adapter, fake provider): the model calls a tool natively, then replies with its result" ``E2E (real adapter, fake provider): the model calls a tool natively, then replies with its result``
            testCase "E2E (real adapter): a transient 503 is retried with backoff, then succeeds" ``E2E (real adapter): a transient 503 is retried with backoff, then succeeds``
            testCase "E2E (real adapter, fake provider): a reply with only text (no tool call) becomes plain speech" ``E2E (real adapter, fake provider): a reply with only text (no tool call) becomes plain speech``
            testCase "E2E (real adapter, fake provider): Chat SSE accumulates content + tool-call args split across multiple chunks" ``E2E (real adapter, fake provider): Chat SSE accumulates content + tool-call args split across multiple chunks``
            testCase "E2E (real adapter, fake provider): the Responses API path greets back through the actual request/response path" ``E2E (real adapter, fake provider): the Responses API path greets back through the actual request/response path``
            testCase "E2E (real adapter, fake provider): the Responses SSE stream surfaces text deltas live to the face" ``E2E (real adapter, fake provider): the Responses SSE stream surfaces text deltas live to the face``
            testCase "E2E (real adapter, fake provider): the Responses API path calls a tool natively, then replies with its result" ``E2E (real adapter, fake provider): the Responses API path calls a tool natively, then replies with its result``
            testCase "E2E (real adapter, fake provider): a mid-stream response.failed faults honestly, never a fabricated reply" ``E2E (real adapter, fake provider): a mid-stream response.failed faults honestly, never a fabricated reply``
            testCase "E2E (real adapter, fake provider): terminal response.incomplete commits the partial turn, not a fault" ``E2E (real adapter, fake provider): terminal response.incomplete commits the partial turn, not a fault``
            testCase "E2E (real adapter, fake provider): response.incomplete with filtered content faults honestly" ``E2E (real adapter, fake provider): response.incomplete with filtered content faults honestly``
            testCase "E2E (real adapter, fake provider): incomplete Responses tool-call stream faults honestly" ``E2E (real adapter, fake provider): incomplete Responses tool-call stream faults honestly``
            testCase "E2E (real adapter, fake provider): the Responses reasoning path replays the encrypted reasoning item across a tool call" ``E2E (real adapter, fake provider): the Responses reasoning path replays the encrypted reasoning item across a tool call``
            testCase "E2E (real adapter, fake provider): fromConfig routes openai-responses to the Responses API path" ``E2E (real adapter, fake provider): fromConfig routes openai-responses to the Responses API path``
            testCase "E2E (real adapter, fake provider): fromConfig routes by explicit provider kind, not profile name" ``E2E (real adapter, fake provider): fromConfig routes by explicit provider kind, not profile name``
            testCase "E2E (real adapter, fake provider): fromConfig refuses OpenAI-compatible profiles without a context window" ``E2E (real adapter, fake provider): fromConfig refuses OpenAI-compatible profiles without a context window``
            testCase "E2E (real adapter, fake provider): resolve applies production discovery and gating" ``E2E (real adapter, fake provider): resolve applies production discovery and gating``
            testCase "E2E (real adapter, fake provider): the Anthropic SSE stream greets back and surfaces text deltas live" ``E2E (real adapter, fake provider): the Anthropic SSE stream greets back and surfaces text deltas live``
            testCase "E2E (real adapter, fake provider): the Anthropic SSE stream assembles a native tool_use, then replies" ``E2E (real adapter, fake provider): the Anthropic SSE stream assembles a native tool_use, then replies``
            testCase "E2E (real adapter, fake provider): an Anthropic classifier refusal (stop_reason) faults honestly, never a silent rest" ``E2E (real adapter, fake provider): an Anthropic classifier refusal (stop_reason) faults honestly, never a silent rest``
            testCase "E2E (real adapter, fake provider): a mid-stream Anthropic error event faults honestly, never a fabricated reply" ``E2E (real adapter, fake provider): a mid-stream Anthropic error event faults honestly, never a fabricated reply``
            testCase "E2E (real adapter, fake provider): a momentary 503 is retried within the budget, then succeeds" ``E2E (real adapter, fake provider): a momentary 503 is retried within the budget, then succeeds``
            testCase "E2E (real adapter, fake provider): the API key is re-resolved per request (uses rotation), not captured once" ``E2E (real adapter, fake provider): the API key is re-resolved per request (uses rotation), not captured once``
            testCase "E2E (real adapter, fake provider): a context-overflow 400 drops the oldest turns and re-thinks" ``E2E (real adapter, fake provider): a context-overflow 400 drops the oldest turns and re-thinks``
            testCase "E2E (real adapter, fake provider): a context overflow the newest turn can't fit faults honestly (bounded, no infinite shrink)" ``E2E (real adapter, fake provider): a context overflow the newest turn can't fit faults honestly (bounded, no infinite shrink)``
            testCase "E2E (real adapter, fake provider): a content-less completed stream is a silent rest, not a fault" ``E2E (real adapter, fake provider): a content-less completed stream is a silent rest, not a fault``
            testCase "E2E (real adapter, fake provider): content-less completed Chat and Responses streams are silent rest" ``E2E (real adapter, fake provider): content-less completed Chat and Responses streams are silent rest``
            testCase "E2E (real adapter, fake provider): streams without terminal completion fault honestly, never silent-rest" ``E2E (real adapter, fake provider): streams without terminal completion fault honestly, never silent-rest``
            testCase "E2E (real adapter, fake provider): Anthropic message_start then message_stop without message_delta faults" ``E2E (real adapter, fake provider): Anthropic message_start then message_stop without message_delta faults``
            testCase "E2E (real adapter, fake provider): malformed terminal tool-call streams fault honestly" ``E2E (real adapter, fake provider): malformed terminal tool-call streams fault honestly``
            testCase "E2E (real adapter, fake provider): malformed SSE data faults honestly even if a terminal event follows" ``E2E (real adapter, fake provider): malformed SSE data faults honestly even if a terminal event follows``
            testCase "E2E (real adapter, fake provider): OpenAI Chat refusal is speech; content-filter still faults" ``E2E (real adapter, fake provider): OpenAI Chat refusal is speech; content-filter still faults``
            testCase "E2E (real adapter, fake provider): Responses refusal streams are surfaced as model speech" ``E2E (real adapter, fake provider): Responses refusal streams are surfaced as model speech``
            testCase "E2E: the shipped galatea.config.example.json parses as JSONC" ``E2E: the shipped galatea.config.example.json parses as JSONC``
            testSequencedGroup "claude-mcp" (unixCase "E2E (MCP): the real client mounts the Claude Code server subprocess and round-trips claude / failure / claude_reply" ``E2E (MCP): the real client mounts the Claude Code server subprocess and round-trips claude / failure / claude_reply``)
        ]
        testList "live" [
            testSequencedGroup "claude-mcp" (testCase "LIVE (opt-in): the real Claude Code agent answers, resumes a session (multi-turn), and fails honestly" ``LIVE (opt-in): the real Claude Code agent answers, resumes a session (multi-turn), and fails honestly``)
            testSequencedGroup "claude-mcp" (testCase "LIVE (opt-in): the real Codex agent answers and continues a thread (multi-turn)" ``LIVE (opt-in): the real Codex agent answers and continues a thread (multi-turn)``)
            testCase "LIVE (opt-in): the model produces a spoken reply to a greeting" ``LIVE (opt-in): the model produces a spoken reply to a greeting``
            testCase "LIVE (opt-in): the models endpoint discovers the window (Anthropic) or honestly reports none (OpenAI)" ``LIVE (opt-in): the models endpoint discovers the window (Anthropic) or honestly reports none (OpenAI)``
            testCase "LIVE (opt-in): the model writes a file when asked, using the fs tool" ``LIVE (opt-in): the model writes a file when asked, using the fs tool``
            testCase "LIVE (opt-in): the model remembers a fact and recalls it on a later turn" ``LIVE (opt-in): the model remembers a fact and recalls it on a later turn``
            testCase "LIVE (opt-in): the model keeps the conversation thread across turns" ``LIVE (opt-in): the model keeps the conversation thread across turns``
            testCase "LIVE (opt-in): prompt caching is wired — a later turn READS the cached prefix" ``LIVE (opt-in): prompt caching is wired — a later turn READS the cached prefix``
        ]
    ]
