# Layout and Configuration

One agent directory contains a persistent agent's configuration, seed, skills,
and durable store. Configuration selects the models, tools, credential
identities, skills, and finite limits available to a run. Goals and profile
remain agent state.

The **host** is the process launcher and operating environment that opens the
agent directory and supplies credentials, adapters, and hard resource limits.
The agent chooses its goals.

All threads in one store share the agent's profile, goals, and memory. The
agent can choose what to disclose within that shared state. Mechanical
isolation between principals requires separate agent directories and
capability bindings.

## Agent Directory

The host explicitly selects whether to create or open an agent and selects its
directory:

```text
<agent-directory>/
  config.json                    # models, tools, credentials, and limits
  seed.md                        # used only when creating the agent
  skills/                        # optional
  store/                         # runtime-owned durable storage
```

Galatea loads no other configuration directory and does not search a working
directory or its parents. Each run validates the directory's `config.json`
once. That snapshot selects what the run may offer. Effective capabilities are
the configured capabilities reduced by current restrictions from the host; a
restriction never adds a capability.
`config.json` names credential identities, never secret values. Credential
stores supply those values without changing configuration or granting
permission. Ordinary content and model names grant nothing.

The agent directory, runtime state, configuration, and credential stores remain
outside every model-invoked filesystem or process capability, including through
aliases. An adapter that cannot enforce this separation does not satisfy the
target state-integrity boundary.

Changing `config.json` affects later runs. Live restrictions come from a
host-owned gate shared by all runs.

One dispatcher at a time owns provider calls and action dispatch for a store.
It may run independent work concurrently. Other runs may admit input and start
or resume threads, but all provider calls and action dispatch pass through the
current dispatcher. A replacement cannot dispatch until the former dispatcher
is prevented from sending further work.

The dispatcher checks restrictions and records authorization under the same
serialization boundary used for restriction changes. That authorization is the
boundary between blocked and possibly sent. Revocation prevents later
authorization but does not erase an authorized attempt or its recovery
requirements.

A credential identity denotes one stable external principal and authority
scope. Its secret may rotate while that binding remains the same. Each attempt
records a non-secret authority binding sufficient to reconcile the same
external principal; rebinding the identity cannot retarget open work.

Another run may open the same agent directory and start or resume a thread. The
runtime checks that each proposal's context is still current as defined by the
agent loop.

## Creating and Opening an Agent

Create requires an agent directory with valid `config.json` and `seed.md` but
no initialized `store/`. Galatea creates the store, records the exact seed and
its source, and initializes the current profile.

Open requires a valid `store/` and uses its recorded state. It does not consult
the current seed for identity or profile. Create never falls back to open, and
open never creates a new agent.

Every run records a startup event and starts or resumes a thread. Later seed
edits do not change an existing agent.

A later run may select a different model or tool implementation for new work.
Actions already recorded, uncertain, or possibly running keep the adapter,
effective configuration, and recovery information recorded when they started.

## Seed and Skills

`seed.md` initializes the current profile from free-form text. Skills can
influence later model decisions. Neither grants file, process, network,
credential, or disclosure access.

Each skill follows the [Agent Skills specification](https://agentskills.io/specification).
It is one directory named for the skill, with a required `SKILL.md` and optional
`scripts/`, `references/`, and `assets/`. `SKILL.md` contains the required
`name` and `description` metadata followed by Markdown instructions. The
catalog exposes only names and descriptions. Full instructions load when
selected; referenced resources load on demand.

A skill teaches a procedure. Its instructions and `allowed-tools` cannot add a
capability absent from the effective configuration. Galatea bounds discovery
and each loaded value.

Galatea records each loaded skill file's exact content and source before using
it. Unused package files need not be copied.

## Model Configuration

Each model option defines:

- one provider protocol, endpoint, model, and credential identity;
- finite context, response, time, retry, and protocol limits;
- allowed disclosure and conservatively enforceable spend limits;
- optional provider continuation or replay support.

Protocol selection is explicit. Galatea does not infer a protocol from a model
name or silently change request meaning after rejection.

Before each model call, the runtime records the actual context, provider,
model, endpoint, credential identity, adapter, and reserved resources. A retry
is another bounded call unless the provider can safely resume the same one.
Only the store's current dispatcher may authorize and send its recorded
attempt.

The reservation covers the call's worst-case permitted disclosure and spend.
If a response cannot be recovered, that attempt produces no proposal and its
known or worst-case usage is settled before another attempt is admitted.

Provider sessions, replay data, and provider compaction may optimize calls only
while disposable. Agent continuity and semantic facts never depend on them.

## Tool Configuration

Each offered tool defines:

- its plain model-visible name and description;
- a bounded input and output schema;
- one implementation;
- required credentials and permissions;
- effects, conflicts, repeatability, and recovery;
- time, resource, retained-output, and spend limits.

Safety properties come from host configuration or a trusted adapter. Tool
discovery cannot make an operation appear safer than those bounds. Missing
effect, conflict, repeatability, or recovery information receives the
conservative default.

The host checks permission before publishing a tool. The current dispatcher
checks it again when authorizing an external attempt. A message, file, model
output, or discovered tool description cannot grant permission.

A later run may remove a tool from future contexts. It must retain the old
adapter or another valid recovery path while an earlier call remains
undispatched, uncertain, or possibly running.

### MCP

An MCP mount selects one transport, endpoint or command, credential,
permission, prefix, deadline, and message limit.

Discovery is untrusted input. Only contracts that pass validation enter the
offered tool set. A failed mount publishes no partial tool. Redirects, remote
sessions, and server-side approval state do not widen configured access.
Discovered schemas and descriptions cannot grant permission or assert trusted
concurrency and retry properties.

## Working Directory and Output

A thread may record a default working directory when it starts. Threads of the
same agent may use different directories or the same directory. Every local
action records its exact working directory; it never depends on a
process-global current directory.

A working directory does not select configuration, identify the agent, grant
access, or define an operating-system sandbox.

Model output alone creates no file. A committed local action writes a generated
regular file to an explicit permitted path, normally within the thread's
working directory. The file remains a mutable external resource. Galatea
records the action and result; it retains exact bytes only under the
[Exact Content](memory.md#exact-content) rule.

Reading agent state requires access to the store. Sending text, files, or media
to another process or service is an outbound action. A reply action records its
exact content or content reference, recipient, channel, thread, disclosure,
limits, and stable delivery identity in the committed transition.

History distinguishes the committed reply intent from the adapter's delivery
outcome. A failed or uncertain delivery remains visible and follows ordinary
action recovery. Existing reply, history, and goal records remain intact.

## Limits

Every resource that can grow or remain active has a configured count, size,
time, or spend limit. This includes stored values, contexts, queued events,
active threads, calls, retries, processes, reminders, disclosure, and unresolved
operations.

Before accepting a transition, the runtime preserves enough capacity for an
honest minimum next context and its response. Before starting external work, it
reserves enough capacity to record success, failure, uncertainty, and recovery.
Ordinary event admission cannot consume the recovery reserve.

Reaching a per-transition work limit yields with remaining work visible.
Reaching a hard resource limit blocks new affected work; it does not erase
state or claim that a goal succeeded.

Shared quotas and mutable resources may use a host-level lock and reservation.
Locks prevent conflicting operations from running at the same time.
Reservations prevent shared capacity from being overcommitted. Neither selects
goals or interprets results.
