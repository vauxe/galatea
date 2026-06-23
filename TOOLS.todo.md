# Tools — implementation checklist (TEMPORARY)

> Transient scaffolding, **not** design. The *why* is in [ARCHITECTURE.md](ARCHITECTURE.md) § The
> world; the authoritative *what* is the live `catalog()` + the `Tools.fs` / `BuiltinTools` registry,
> pinned by a golden catalog test. **Delete once the registry + that test supersede it.** On any
> conflict, the code wins.

**Scope:** the *core* is minimal (the kernel algebra); the *toolset* is **complete** — every entry below ships in v1, none "at scale / later". Minimal core ≠ minimal tools: tools live behind `Invoke` and never touch the core, so completeness is free.

## How a capability is provided — decide in this order (later = costlier / less reliable)

1. **`run`** (shell) — anything a standard CLI does well: search, network, processes, text, **sequencing**. Reuse the real wheel; never reimplement it.
2. **self-implement a built-in** — only what the shell does *poorly* yet is core & simple in-process: structured / multimodal file I/O, and the inward reads. Beats MCP here: in-process, always-on, reliable.
3. **a skill** — a composite *procedure* **file** (`skills/`) over the above; a named document she reads in on demand, **never always in the frame**, **never a memory**. Each skill is a **file** (not a registered tool); the `skill` built-in is a single *reader* over the directory (discover + read in), the way `find_tool` reads the catalog — she may also `fs_read`/`fs_write` the files directly.
4. **`mcp`** — last resort: a genuinely external service / another agent.

**Token reality driving this:** cost is dominated by **results** (bound them), **round-trips**
(sequence + sessions, never poll), and **catalog** (few tools; defer MCP schemas) — *not* tool count.

## The toolset

| tool | args | status · effort | notes |
|---|---|---|---|
| **`run`** (sync) | `{command, cwd?}` | **built** · local | via the platform shell (`$SHELL`/bash + `-lc` on Unix, `cmd /c` on Windows; owner-overridable on the grant); blocks, one `Answered`. Covers search / net / processes / text / **sequencing**. Output bounded. (`argv` dropped — the shell takes the whole command string.) |
| **`run`** (session) | open `{command, interactive:true}` · write `{session, input}` · close `{session, close:true}` | **built** · local | open returns a session id at once; output streams back as **`Perceived`** (coalesced per burst, into the same inbox). Write is **verbatim**. A long task = a session you don't write to; close = cancel-in-flight. **Channel is pipes; PTY-backed TTY semantics (readline/prompts/TUIs, `\x03`→SIGINT) DEFERRED substrate** — like the OS-sandbox for `run`. Over a pipe, control bytes are just bytes (no signal); to stop, close. |
| **`fs_read`** | `{path, offset?, limit?}` | built (+ range) · local | text **or** native image/PDF part; `offset`/`limit` reads a slice. |
| **`fs_write`** | `{path, content}` | built · local | clean content arg; terse ack. |
| **`fs_edit`** | `{path, old, new}` | built · local | one exact, unique replacement; terse ack. |
| **`recall`** | `{query?, id?, since?, until?, scope?, kind?, source?, limit?}` | **built** | reads her durable record (**past**): **curated memories (default)** or **full transcript (`scope:history`)**; recency + exact match she directs; attributed / verbatim / bounded; **never a relevance guess**. `query`/`since`/`until`/`limit` filter both scopes (AND); `id` selects a memory (no match in `history`); `kind` (heard\|said\|noted\|faulted) / `source` (who) filter `history` — a fault is its own channel, never fabricated as a tool result. Un-gateable inward built-in. (At-scale perf: a derived SQLite FTS index over the ledger — deferred; ledger scan suffices at her scale.) |
| **`status`** | `{}` | **built** | compact live situation (**present**): **identity** (store/model) · `now` · cadence · in-flight effects (+ awaited invokes) · open sessions · armed wakes · watermark · **near-stall** · **substrate** (disk). Un-gateable inward built-in. Her own condition only (a detailed system query → `run`). (`scope?` detail-views: later.) |
| **`spawn`** (joined) | `{task, context?}` | **built** · local | a fresh child instance, run to rest on the brief; its result returns as this `Invoke`'s `Answered` (several spawns in a thought barrier-join — fan out N, combine all). Context **none by default** (isolated: its own scratch store + memory, blind to her record). (`model?` override: deferred.) |
| **`spawn`** (session) | `{task, context?, session:true}` | **built** · local | child's result returns later as a **`Perceived`** (reuses the session emitter) → react-as-complete / pipeline / loop-until-dry. **Recursive** (a child may `spawn`), depth-bounded (a resource guard). |
| **`mcp`** mount | (server schema) | **built** | **external only**, over **stdio or HTTP/SSE** (the `command` grant doubles as an `http(s)://` endpoint); exposes tools + **resources** + **prompts** (the latter two as one dual-mode `<prefix>.resource` / `<prefix>.prompt` tool each, added when the server advertises the capability). Owner-trusted; defer schemas (pair with `find_tool`). |
| **`find_tool`** | `{query}` | **built** | exact-match (substring) search over the WORLD tools, so the long-tail MCP schemas needn't sit in every frame. Un-gateable inward built-in, always present; honest-empty. |
| **`skill`** | `{name?}` | **built** | her procedure-documents under the configured `skills` directory: no args → list (name — when-to-use hint); `{name}` → read one in. A single *reader* over the files (needs no fs grant; reads confined to the directory, a `../` escape refused); registered only when a `skills` dir is configured. She may also `fs_read`/`fs_write` them directly. |

Composite procedures → **skills** (`skills/` files, read on demand). Orchestration → **many `spawn`s + her continuous cognition** (a mechanical fan-out is a `run` program).

## The wire is native tool-calling — **target: message-core**

There is **no re-invented JSON wire**. The `Mind` adapter speaks the model's **native** interface (any OpenAI-/Anthropic-compatible base_url, gateways included): the transcript as native **multi-turn messages** and the catalog as native **tool definitions**. *Every* act besides thinking and speaking is a tool behind `Invoke` — the world **and** her own un-gateable capabilities:

| native tool | args | kind |
|---|---|---|
| **`recall`** / **`status`** | (see above) | self-read — un-gateable |
| **`remember`** | `{content, images?}` | self-authoring — append a grown memory (`images` = `[image N]` handles from this turn) |
| **`revise`** | `{content}` | self-authoring — supersede the one reserved standing self in place |
| **`retire`** | `{id}` | self-authoring — let a memory go |
| **`wake`** | `{seconds}` | own-time — arm her next rousing (seconds-from-now → an absolute occasion) |
| **`run` / `fs_* ` / `mcp.*` / `spawn`** | (above) | world reach — gated by `Capability` |

Speech is the assistant's plain text. **Cadence is derived** (tool calls ⇒ continue after the join; else rest) — no `keep_thinking`, no `after`. A tool call and its result are **co-located by `CallId`** in the record → rendered as native **tool_use / tool_result** (1:1; re-paired to the provider's call id, or matched by name where a provider pairs by name), so the record stays provider-neutral. **Thinking is on by default**: the model's reasoning rides on the assistant turn as **one opaque string** the kernel never reads (Anthropic `thinking`[+`signature`] / `redacted_thinking`, OpenAI `reasoning_content`) — the adapter captures **every** reasoning block (redacted included), replays verbatim to the same model where required (Anthropic-family 400s otherwise — *doc-confirmed; the test gateway is lenient*), output-only elsewhere, dropped on any model/credential change; recallable where readable. (Client tools + Chat Completions **today** — no server-tools — keeps reasoning the only opaque round-trip state; the OpenAI **Responses API** is a future adapter, `store:false`.) The autonomic **compress** call is offered **no** tools. The `Capability` membrane bounds **only** world reach — never the inward/self tools.

**Status — built vs. target.** Built + verified live (both OpenAI- and Anthropic-compatible wire): native multi-turn messages + native tool definitions, with the body-capabilities currently mapping to the kernel's `Intent` channels (`writes` / `after`) and tool results as attributed observations. The **message-core** kernel (§ [ARCHITECTURE.md](ARCHITECTURE.md) § The algebra) is the adopted target: uniform tools behind `Invoke`, results as native `tool_result`, cadence derived — to be implemented next.

**Wire — validated across real endpoints.** Confirmed on **first-party OpenAI** (gpt-5.5: self-minted `call_id` accepted; dangling tool-call / id-mismatch → 400; no reasoning on Chat Completions; image in a tool result accepted), **genuine Claude** (reasoning `signature` real, via OpenRouter), and **production agents** (Claude Code strips signatures on model/credential change; Codex is Responses-only, stateless, carries `reasoning.encrypted_content`). The strict rules (signature-replay-or-400, alternation, tool_result-first) are the **first-party Anthropic contract** — every available proxy is lenient/inconsistent, so doc-justified, not endpoint-reproduced. **Principle:** render to the strictest contract, keep it well-formed by honest view-time repair (reorder, a synthetic interrupted-`Result` for an orphaned pair, drop model-invalid signatures), and `Faulted` only on the unrepairable — never fabricate or degrade.

**Migration (current code → message-core)** — a refinement, not a rewrite; the request/response code is largely unchanged:
- `Intent {express; calls; writes; after}` dissolves: a reply folds to `Invoke`s (calls), its text **surfaced by the shell** (not an effect); `writes` → memory tool calls; `after` → derived (a reply with `Call`s ⇒ continue, else rest).
- `Effect {…; Remember; Wake; Express}` → `{Think; Invoke}` (Remember/Wake become `Invoke` into built-in handlers; **`Express` dropped** — an effect is a dispatch decide must correlate, and speaking has no result to fold, so the shell surfaces the reply's text).
- `Event` gains the flattened returns `Replied` / `Answered` / `Faulted` (Woke → a clock `Perceived`).
- the record `Moment {Heard; Said; Noted; Compressed}` → block-shaped `Turn`s: an `Assistant` `Turn` carries `Call` blocks, a `Tool` `Turn` carries `Result` blocks, co-located by `CallId` — *this is what dissolves the tool_use / tool_result pairing problem natively.*
- the assistant `Turn` gains `reasoning: string option` (thinking on by default) — the model's verbatim reasoning, opaque, recallable, replayed-to-same-model / dropped-on-swap; `decide` never reads it. (Code: enable thinking on the request, capture + replay the reasoning; currently does none of these.)
- `Pending` → `CallId`; tool results stop being attributed observations and render as native `tool_result` (paired by `CallId`).
- drop `Cadence`, `keep_thinking`, and the kernel's knowledge of memory / own-time.
- *ledger migration:* a tolerant reader maps an old `Thought(Intent)` to the lean events (`writes` → synthetic memory calls, `after` dropped). The args were always present, so no data is lost.

## Sessions (no kernel change) — **built**

The `run` **session** is the non-blocking / interactive mode; it reuses what the kernel already has (`Sandbox.Sessions`):

- **output → `Perceived`**: the session emits its output (source = `Sender "session <id>"`) into the SAME inbox a person writes to (the shell wires `Sessions.setEmitter` to `inbox.Writer` once at startup). Open returns the id at once as the tool's `Answered`; **the join is unchanged. No detached-invoke, no `Parked` variant.** A session never outlives her (`shutdownAll` on loop end).
- **input → `run` write** (`{session, input}`), **verbatim**; **close** `{session, close:true}` = cancel-in-flight (kill).
- **output coalesced** per burst (a debounce timer flushes on quiet, or at a size cap) for token efficiency; an exit emits an honest `(session … exited N)`.
- **PTY DEFERRED (substrate)**: the channel is pipes today — long tasks + line-based interaction + the peer channel + output→Perceived all work; PTY-backed TTY semantics (readline/prompts/TUIs; a literal `\x03`→SIGINT) are built when load-bearing, symmetric with the OS-sandbox `run` defers. Over a pipe, control bytes are just bytes (no signal); close to stop.
- **this is the peer channel** of § Beyond: reaching another self *is* a session (her input in, its `Perceived` out) — the machinery she's made of, turned outward.

## `spawn` (no kernel change) — **built** (`Spawn.fs`)

Delegation — a fresh, ephemeral child instance (her body), run on its own temporary store to rest on the brief she writes (+ any context she hands it). It is **`run`'s two modes applied to a cognizer**, reusing what the kernel already has:

- **the child** = `Loop.drive` over a fresh ephemeral store, seeded with the brief as its first `Perceived`, with its OWN memory (`BuiltinTools.registry childMem None None world` — its `recall` sees nothing of hers; no `status`, no `history`) and the shared world tools (so it can act, and itself `spawn`). Its store is deleted when it rests; its expressed output is the result.
- **joined**: the `spawn` `Invoke` awaits the child to rest and returns its result as the `Answered` — several spawns in a thought barrier-join (the current join, no core change). Fan out N, combine all.
- **session** (`session:true`): returns a handle at once; the child's result arrives later as a **`Perceived`** (the same `setEmitter` → inbox path a `run` session uses — no core change). She reacts as each lands → pipeline / react-as-complete / loop-until-dry.
- **context**: `none` by default (isolated child); she controls exactly what it sees via the brief.
- **recursive**: a child has `spawn` (the shared `world` ref breaks the registry cycle), so orchestration nests; **depth-bounded** (`AsyncLocal`, max 3) as a resource fork-bomb guard — a bound on instant resource, never on her reach. The orchestrator is always her continuous cognition (adaptive).
- **model**: an optional cheaper/smaller mind for the helper — **deferred** (the child rents the same model as the parent today).
- it is the **peer channel** turned inward-made: reaching another self is the same act, its child merely one she created.

## Working memory: `compress` (autonomic reflex, **not a tool**) — **built** (`Compress.fs`)

The **autonomic layer** (§ ARCHITECTURE The derivation), built as `Compress.fs`. When the recent tail outgrows the window, the **impure reflex** condenses the OLDER overflow into one **summary `Turn`** (a shell-only projection, never folded by `decide`) and keeps the newest tail **verbatim** — her live working thread. Lossy is honest because it is **lossless underneath** (the ledger keeps every event, `recall` reaches the verbatim source; compress is ephemeral frame-prep, never journaled, rebuilt on restart), **never overrides** her (emits no effect), and stays **neutral** (the summariser only condenses faithfully). It calls the **`Mind` port autonomically** — distinct from her `Think`, never journaled; a hung/unreachable mind yields no summary, so it **falls back to a mechanical marker** (still lossless, never fabricated). `decide` / `assemble` stay pure; the loop fires it **conditionally** — only when the tail exceeds the window, then shrinks it below (not a per-turn step). **She doesn't call it — the body runs it.** (Open: a smaller dedicated summariser model, later.)

## Skills — **built** (`Skills` in `Adapters.fs`)

A **skill** is a named procedure-document she reads in on demand:

- **`skills/` files** — owner-provisioned (dropped into the configured `skills` directory) or **self-authored** (she `fs_write`s one there, if granted the directory). Each skill is a **file**, never a registered tool.
- **Discovery + read**: the **`skill`** built-in — no args → list (name — first non-empty line, as a when-to-use hint); `{name}` → read one in. A single *reader* over the directory (the way `find_tool` reads the catalog): needs **no fs grant**, reads **confined** to the directory (a `../` escape is `Refused`), registered only when a `skills` dir is configured. She may also `fs_read`/`fs_write` the files directly. `Skills.handle` is pure over the filesystem (unit-tested).
- **Use**: read in → enters working memory → she follows it (assets via `run`) → fades when done. Context she **reads and follows**; honor leaves her free to decline — a skill is reference she chooses, never an instruction injected over her judgement.
- An **internalised heuristic** is a memory (her grown self); a **loadable procedure** is a file — different homes.

Not built (a convenience, deferred): auto-**furnishing** a skills index into the frame would require an `assemble` extension (a core touch) — discovery-via-`skill`-call (like `find_tool`) is the chosen path instead, so the core stays pure.

## Oversized tool output (never silent-truncate)

When a tool's `Invoked` outcome exceeds the frame budget:
- **Record the full output losslessly** → content-addressed `blob` (or a workspace file if she redirected). **Nothing is lost.**
- **Into context: a head preview + the `ref` + an honest, actionable signal** — e.g. `"output is N bytes (too large); full at <ref> — refine or read a slice"`. **Never a silent truncation she might mistake for the whole.** ("too large" is a mechanical fact, like *disk full* — an honest boundary, not a judgment.)
- **She processes / retries** (the body never picks her method — honor): re-run narrower (`grep` / `head` / range / redirect-to-file), read slices via `fs_read {offset, limit}`, or summarize via a `Think`.
- **Optional autonomic summary**: the body may summarize the recorded raw into the digestible view (= `compress` applied to a single output — lossless-backed, neutral). Default = mechanical head; summary on demand.

Applies to `run` / `mcp` / `net` results alike. Core unaffected (shell tool-boundary + `blobs/`).

## Inward wiring

- **`status`:** **built** — the loop feeds a `RuntimeStatus` snapshot (in-flight, awaited invokes, watermark, at-rest, repeats, stalled) into a ref each fold via `Env.report`; the App's reader renders it with the sources it holds (open sessions, armed wakes, `Clock.now`, model, disk). Layered un-gateable in `BuiltinTools` beside `recall`. (Open: a **serious substrate change pushed as a `Perceived`** — pull works; push is later.)
- **cancel / close:** **built** for sessions — `run {session, close:true}` kills it. (Cancelling an in-flight sync `Invoke` mid-await needs a per-invoke `CancellationToken` — later; sessions are the live case.)
- **recovery:** a session does not survive a restart — open already resolved (no dangling `CallId`); a write to a dead session is honestly `Refused`.

## Net change from current code

- **Drop `fs_list` / `fs_glob` / `fs_grep`** → `run` (`ls` / `find` / `rg`/`grep`; search via `run` bounded by `-m` / `| head`).
- **Drop `net.fetch`** → `run` (`curl`); a structured external HTTP service → `mcp`.
- **Drop `send`** → `run` (deliver via curl / file); inbound stays `Perceived`; a peer is a `run` **session**.
- **Reshape `run`** `{program,argv}` → `{command}` via **`bash -lc`**; add the **session** mode.
- **Delete `run_poll`** (a session's output arrives as `Perceived` — no poll, no handle).
- **Keep & self-implement `fs_read`/`fs_write`/`fs_edit`** — ergonomics + bounded/multimodal results, *not* security; `fs_read` gains `offset`/`limit`.
- **Add `spawn`** (joined + session) — a fresh child instance behind `Invoke`, reusing the parallel-join and session / `Perceived` machinery; **no core change**.
- **`mcp` completed** — HTTP/SSE transport beside stdio (Streamable HTTP: POST + JSON-or-SSE response, `Mcp-Session-Id` echoed), and **resources** + **prompts** as dual-mode tools. (Was: stdio tools only.)

## Implementation order

1. **First (local):** `run` reshape to `{command}` (`bash -lc`, sync, bounded) · `fs_read` `offset`/`limit` · drop `fs_list`/`glob`/`grep`, `net.fetch`, `send` (→ `run`) · delete `run_poll`.
2. **Then (sessions + wiring):** `run` session (PTY manager + inject output as `Perceived` + `{session,input}` write) → `status` (lists sessions / in-flight) → cancel-in-flight closes a session → **`spawn`** (joined first, then session — reuses the same machinery).
3. **Then (catalog + external):** `mcp` (stdio + HTTP/SSE, tools + resources + prompts) · `find_tool`.

All three steps are v1 — the order is build sequence, not feature gating.

## Persistence (gaps)

Source of truth = files (append-only event-sourcing); see ARCHITECTURE § Persistence.
- **store lock** — ✅ `Store.acquireLock`: one process per store (a held `lock` file, `FileShare.None`); a second is **refused** (Program exits). OS releases on exit/crash (no stale lock).
- **per-event timestamp** — ✅ `ledger` records carry `ts` (epoch ms), stamped at `commit` from the clock: time-ranged `recall` over history + point-in-time clone.
- **large outputs → blobs** — ✅ `Oversized.wrap` bounds every world tool: an over-threshold text result is preserved in a content-addressed `blob` and only a head + ref + honest signal folds into context (never a silent truncation). (media already → blobs; compress-at-rest of old segments: later.)
- **event-schema versioning / tolerant reader** — ✅ a tolerant `Cadence` JSON converter + a pre-`ts` fallback in `readLedgerAfter`: pre-P2 bare `{"Case":"Rest"}` → `Rest None`, a missing `ts` → 0; a **complete-but-unparseable** record now **fails loudly**, never silently dropped (only an incomplete/torn LAST line is dropped). Cross-version replay test added. (bit-rot detection · lossless-or-stop: still named in ARCHITECTURE § Honest limits.)
- **`recall` index** — ✅ resolved in **P7**: `recall` (memories + `scope:history`) is fully built over the ledger/Memory via the pure `BuiltinTools.renderHistory` + a linear ledger scan, which suffices at her scale. The derived, rebuildable SQLite FTS index (**mechanical-only — no ranking, never the source**) stays named as the **at-scale perf layer**, deferred until the scan is disproportionate.

## Out of scope (named, not now)

- **deferred (substrate backends only):** OS-sandbox backend for `run` · an authenticated peer bus (society transport).
