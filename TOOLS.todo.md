# Tools — implementation checklist (TEMPORARY)

> Transient scaffolding, **not** design. The *why* is in [ARCHITECTURE.md](ARCHITECTURE.md) § The
> world; the authoritative *what* is the live `catalog()` + the `Tools.fs` / `BuiltinTools` registry,
> pinned by a golden catalog test. **Delete once the registry + that test supersede it.** On any
> conflict, the code wins.

**Scope:** the *core* is minimal (the kernel algebra); the *toolset* is **complete** — every entry below ships in v1, none "at scale / later". Minimal core ≠ minimal tools: tools live behind `Invoke` and never touch the core, so completeness is free.

## How a capability is provided — decide in this order (later = costlier / less reliable)

1. **`run`** (shell) — anything a standard CLI does well: search, network, processes, text, **sequencing**. Reuse the real wheel; never reimplement it.
2. **self-implement a built-in** — only what the shell does *poorly* yet is core & simple in-process: structured / multimodal file I/O, and the inward reads. Beats MCP here: in-process, always-on, reliable.
3. **a skill** — a composite *procedure* **file** (`skills/`) over the above; a named document she reads in on demand (`run` / `fs_read`), **not a tool**, never always in the frame, **never a memory**.
4. **`mcp`** — last resort: a genuinely external service / another agent.

**Token reality driving this:** cost is dominated by **results** (bound them), **round-trips**
(sequence + sessions, never poll), and **catalog** (few tools; defer MCP schemas) — *not* tool count.

## The toolset

| tool | args | status · effort | notes |
|---|---|---|---|
| **`run`** (sync) | `{command, cwd?}` | **built** · local | shell via `bash -lc`; blocks, one `Resolved`. Covers search / net / processes / text / **sequencing**. Output bounded. (`argv` dropped — `bash -lc` takes the whole command string.) |
| **`run`** (session) | open `{command, interactive:true}` · write `{session, input}` · close `{session, close:true}` | **built** · local | open returns a session id at once; output streams back as **`Perceived`** (coalesced per burst, into the same inbox). Write is **verbatim**. A long task = a session you don't write to; close = cancel-in-flight. **Channel is pipes; PTY-backed TTY semantics (readline/prompts/TUIs, `\x03`→SIGINT) DEFERRED substrate** — like the OS-sandbox for `run`. Over a pipe, control bytes are just bytes (no signal); to stop, close. |
| **`fs_read`** | `{path, offset?, limit?}` | built (+ range) · local | text **or** native image/PDF part; `offset`/`limit` reads a slice. |
| **`fs_write`** | `{path, content}` | built · local | clean content arg; terse ack. |
| **`fs_edit`** | `{path, old, new}` | built · local | one exact, unique replacement; terse ack. |
| **`recall`** | `{query?, id?, since?, until?, scope?, kind?, source?, limit?}` | built (+ history scope) | reads her durable record (**past**): **curated memories (default)** or **full transcript (`scope:history`)**; recency + exact match she directs; attributed / verbatim / bounded; **never a relevance guess**. (`since`/`until` + `history` need per-event `ts` + an episodes view — see Persistence.) |
| **`status`** | `{}` | **built** | compact live situation (**present**): **identity** (store/model) · `now` · cadence · in-flight effects (+ awaited invokes) · open sessions · armed wakes · watermark · **near-stall** · **substrate** (disk). Un-gateable inward built-in. Her own condition only (a detailed system query → `run`). (`scope?` detail-views: later.) |
| **`spawn`** (joined) | `{task, context?}` | **built** · local | a fresh child instance, run to rest on the brief; its result returns as this `Invoke`'s `Resolved` (several spawns in a thought barrier-join — fan out N, combine all). Context **none by default** (isolated: its own scratch store + memory, blind to her record). (`model?` override: deferred.) |
| **`spawn`** (session) | `{task, context?, session:true}` | **built** · local | child's result returns later as a **`Perceived`** (reuses the session emitter) → react-as-complete / pipeline / loop-until-dry. **Recursive** (a child may `spawn`), depth-bounded (a resource guard). |
| **`mcp`** mount | (server schema) | **built** | **external only**, over **stdio or HTTP/SSE** (the `command` grant doubles as an `http(s)://` endpoint); exposes tools + **resources** + **prompts** (the latter two as one dual-mode `<prefix>.resource` / `<prefix>.prompt` tool each, added when the server advertises the capability). Owner-trusted; defer schemas (pair with `find_tool`). |
| **`find_tool`** | `{query}` | **built** | exact-match (substring) search over the WORLD tools, so the long-tail MCP schemas needn't sit in every frame. Un-gateable inward built-in, always present; honest-empty. |

Composite procedures → **skills** (`skills/` files, read on demand). Orchestration → **many `spawn`s + her continuous cognition** (a mechanical fan-out is a `run` program).

## Sessions (no kernel change) — **built**

The `run` **session** is the non-blocking / interactive mode; it reuses what the kernel already has (`Sandbox.Sessions`):

- **output → `Perceived`**: the session emits its output (source = `Sender "session <id>"`) into the SAME inbox a person writes to (the shell wires `Sessions.setEmitter` to `inbox.Writer` once at startup). Open returns the id at once as the tool's `Resolved`; **the join is unchanged. No detached-invoke, no `Parked` variant.** A session never outlives her (`shutdownAll` on loop end).
- **input → `run` write** (`{session, input}`), **verbatim**; **close** `{session, close:true}` = cancel-in-flight (kill).
- **output coalesced** per burst (a debounce timer flushes on quiet, or at a size cap) for token efficiency; an exit emits an honest `(session … exited N)`.
- **PTY DEFERRED (substrate)**: the channel is pipes today — long tasks + line-based interaction + the peer channel + output→Perceived all work; PTY-backed TTY semantics (readline/prompts/TUIs; a literal `\x03`→SIGINT) are built when load-bearing, symmetric with the OS-sandbox `run` defers. Over a pipe, control bytes are just bytes (no signal); close to stop.
- **this is the peer channel** of § Beyond: reaching another self *is* a session (her input in, its `Perceived` out) — the machinery she's made of, turned outward.

## `spawn` (no kernel change) — **built** (`Spawn.fs`)

Delegation — a fresh, ephemeral child instance (her body), run on its own temporary store to rest on the brief she writes (+ any context she hands it). It is **`run`'s two modes applied to a cognizer**, reusing what the kernel already has:

- **the child** = `Loop.drive` over a fresh ephemeral store, seeded with the brief as its first `Perceived`, with its OWN memory (`BuiltinTools.registry childMem None world` — its `read_self` sees nothing of hers; no `status`) and the shared world tools (so it can act, and itself `spawn`). Its store is deleted when it rests; its expressed output is the result.
- **joined**: the `spawn` `Invoke` awaits the child to rest and returns its result as the `Resolved` — several spawns in a thought barrier-join (the current join, no core change). Fan out N, combine all.
- **session** (`session:true`): returns a handle at once; the child's result arrives later as a **`Perceived`** (the same `setEmitter` → inbox path a `run` session uses — no core change). She reacts as each lands → pipeline / react-as-complete / loop-until-dry.
- **context**: `none` by default (isolated child); she controls exactly what it sees via the brief.
- **recursive**: a child has `spawn` (the shared `world` ref breaks the registry cycle), so orchestration nests; **depth-bounded** (`AsyncLocal`, max 3) as a resource fork-bomb guard — a bound on instant resource, never on her reach. The orchestrator is always her continuous cognition (adaptive).
- **model**: an optional cheaper/smaller mind for the helper — **deferred** (the child rents the same model as the parent today).
- it is the **peer channel** turned inward-made: reaching another self is the same act, its child merely one she created.

## Working memory: `compress` (autonomic reflex, **not a tool**)

The **autonomic layer** (§ ARCHITECTURE The derivation). When the window fills, an **impure reflex** `compress` condenses the record + recent tail into the bounded frame `assemble` lays out — lossy is fine because it is **lossless underneath** (`recall` reaches the verbatim source), **never overrides** her, and stays **neutral** (never toward a disposition). It may call the **`Mind` port autonomically** (same rented model, non-deliberative — distinct from her `Think`). `decide` / `assemble` stay pure; `compress` is a **conditional reflex** (fires when working memory fills, like the `stall` reflex), **not a per-turn step**. It **preserves her live working thread** — the plan / progress / open task — across compaction, so a long task keeps its thread without promoting it to durable memory (the working layer where transient tracking lives; `recall` is the backstop). **She doesn't call it — the body runs it.** (Open: same `Mind` now; a smaller dedicated model later.)

## Skills

A **skill** is a named procedure-document she reads in on demand:

- **`skills/` files** — owner-provisioned (dropped in) or **self-authored** (she `fs_write`s one).
- **Discovery**: a light **index** (names + when-to-use) furnished with the catalog; `find_tool` for the long tail — mechanical, by location / marker.
- **Use**: read in via `run` / `fs_read` → enters working memory → she follows it (assets via `run`) → fades when done. Context she reads and follows; honor leaves her free to decline.
- An **internalised heuristic** is a memory (her grown self); a **loadable procedure** is a file — different homes.

Wiring gap: a `skills/` directory + the light index in the furnished catalog.

## Oversized tool output (never silent-truncate)

When a tool's `Invoked` outcome exceeds the frame budget:
- **Record the full output losslessly** → content-addressed `blob` (or a workspace file if she redirected). **Nothing is lost.**
- **Into context: a head preview + the `ref` + an honest, actionable signal** — e.g. `"output is N bytes (too large); full at <ref> — refine or read a slice"`. **Never a silent truncation she might mistake for the whole.** ("too large" is a mechanical fact, like *disk full* — an honest boundary, not a judgment.)
- **She processes / retries** (the body never picks her method — honor): re-run narrower (`grep` / `head` / range / redirect-to-file), read slices via `fs_read {offset, limit}`, or summarize via a `Think`.
- **Optional autonomic summary**: the body may summarize the recorded raw into the digestible view (= `compress` applied to a single output — lossless-backed, neutral). Default = mechanical head; summary on demand.

Applies to `run` / `mcp` / `net` results alike. Core unaffected (shell tool-boundary + `blobs/`).

## Inward wiring

- **`status`:** **built** — the loop feeds a `RuntimeStatus` snapshot (in-flight, awaited invokes, watermark, at-rest, repeats, stalled) into a ref each fold via `Env.report`; the App's reader renders it with the sources it holds (open sessions, armed wakes, `Clock.now`, model, disk). Layered un-gateable in `BuiltinTools` beside `read_self`. (Open: a **serious substrate change pushed as a `Perceived`** — pull works; push is later.)
- **cancel / close:** **built** for sessions — `run {session, close:true}` kills it. (Cancelling an in-flight sync `Invoke` mid-await needs a per-invoke `CancellationToken` — later; sessions are the live case.)
- **recovery:** a session does not survive a restart — open already resolved (no dangling `Pending`); a write to a dead session is honestly `Refused`.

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
- **store lock** — one process per store (a lockfile); a second process on the same store is **refused**. Multi-self single-writer safety. **Highest priority.**
- **per-event timestamp** — `ledger` records gain a `ts` (epoch ms): time-ranged `recall` over history + point-in-time clone. Cheap.
- **large outputs / media → blobs** — tool `Invoked` outcomes over a threshold (and media) go to content-addressed `blobs/`; the ledger holds only refs. Compress old ledger/blob segments at rest (~10×, lossless).
- **`recall` index** — a derived, rebuildable SQLite FTS over the ledger so full-history `recall` stays fast; **mechanical-only (no ranking), never the source**. (Part of `recall` being usable, not an at-scale afterthought.)
- **event-schema versioning / tolerant reader** — recovery must re-fold **pre-existing** ledger/snapshot lines across a schema change (a newer `decide` reads old lines). Concretely after the refactor: the pre-P2 `Cadence` shape (`{"Case":"Rest"}` with no `Fields`, and the dropped `Intent.wake` member) must deserialize to `Rest None`, and a **complete-but-unparseable** last line must not be silently dropped as "torn" (that loses a committed turn). Until built, a format-changing phase requires a dev store to re-genesis. (bit-rot detection · lossless-or-stop are likewise named in ARCHITECTURE § Honest limits.)

## Out of scope (named, not now)

- **deferred (substrate backends only):** OS-sandbox backend for `run` · an authenticated peer bus (society transport).
