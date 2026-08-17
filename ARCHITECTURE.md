# Architecture

This file defines Galatea's architecture contract.

- This file owns the goal and shared rules.
- Subsystem notes under `docs/` own subsystem details.
- [README Current Status](README.md#current-status) owns implementation status.
- [SECURITY.md](SECURITY.md) owns current security claims.
- [AGENTS.md](AGENTS.md) owns contributor workflow.

## Goal

Galatea is a persistent autonomous agent. It can form goals, learn from
experience, keep commitments, understand people, and make sustained progress
on complex problems. Each message enters as an event. The agent decides what to
pursue and how to respond.

## Facts

- A model invocation has finite input and output capacity. It may fail or never
  return.
- The agent observes and affects the outside world only through interfaces,
  which may fail. A returned value proves only what its interface guarantees.
- Execution may stop at any point. A durable state commit and an arbitrary
  external effect cannot be assumed to share one atomic transaction; the
  effect may happen or continue without a definite local result.
- Available storage, compute, and external capacity are finite at any time.

Continuity must therefore survive individual model calls and process restarts.
The design must operate within available capacity, trust observations only as
far as their sources justify, and preserve uncertainty when an external effect
cannot be determined.

## Design

The model makes semantic choices: what matters, what to say, what to pursue,
and how experience changes its understanding. The runtime owns mechanical
correctness: durable admission, validation, state commits, dispatch, conflict
detection, recovery, and limit enforcement. The host supplies models, tools,
credentials, and hard restrictions. The agent chooses its goals.

Agent state changes only through a durable runtime commit. A validated agent
transition accepts an event and may change the profile, goals, memory, and
action intents. The runtime may otherwise advance only mechanical records
required by committed calls, actions, reminders, limits, and recovery. Such a
change may create a sourced event; it cannot add an accepted interpretation or
alter a current semantic view.

The raw store is exposed only through bounded runtime interfaces. Any external
boundary used for model-invoked filesystem or process access must keep the raw
store unreachable. The implemented unconfined adapters enforce configured
permissions; [SECURITY.md](SECURITY.md) defines their operating boundary.

Generated state views are disposable projections. Reading or editing one can
never observe or change authoritative agent state; the runtime rebuilds it from
the store.

Every input and observation keeps runtime-owned source information. The source
identifies the observing interface and channel, plus any authenticated
principal and assurance it actually established. An identity asserted only by
content remains content.

## State

Agent state is the durable information Galatea must preserve to make future
decisions or recover unfinished work. If two different pasts could require
different behavior under the same future `Event` and `Capabilities`, state
preserves that difference.

It has three logical parts:

- **Current understanding and intentions:** profile, goals, and memory.
- **Retained experience:** history.
- **Unfinished work:** pending events, open operations, and active reminders.

Storage may represent these logical parts differently. Events and current
capabilities are inputs to a transition, while model context is a bounded
projection of state.

The **profile** is the agent's current understanding of itself: personality,
values, interests, abilities, limits, and uncertainties. **Goals** are current
interests, questions, commitments, and work to revisit. A request becomes a
goal only when the agent accepts it. Completing, deferring, or retiring a goal
is an explicit agent judgment that retains its reason and relevant evidence.
Unfinished operations retain their own status and recovery requirements.

**Memory** is information the agent chooses to reuse, including experience,
relationships, preferences, summaries, and exact references. The agent updates
profile, goals, and memory explicitly; external content cannot change them
directly, and the runtime does not decide their semantic meaning.

Semantic state changes are limited to replacing the profile; creating or
revising a goal; changing a goal's status; creating, revising, pinning, or
retiring memory; and retiring named history detail. Each change to an existing
current value names the revision the model read. The runtime assigns every new
identity. Semantic meaning remains owned by the model's validated proposal.

**History** records inputs, replies, state updates, tool calls, results,
reminder deliveries, and visible failures with stable identities and sources.
Updating a current view never rewrites retained history.

**Pending events** are durably admitted occurrences awaiting acceptance by an
agent transition. **Open operations** are model calls or actions that await
dispatch, have an uncertain invocation outcome, or may still be running.
**Active reminders** are self-authored future inputs whose one-time delivery
remains pending or whose recurring schedule remains enabled.

A **thread** is a stable relation over history and unfinished work. It groups
one ordered event stream, a default working directory, and its open operations.
Threads share the agent's profile, goals, and memory. A thread persists across
process, provider, and tool sessions; a session is a temporary runtime
resource. Threads belong to the same agent. Subagents use isolated model
contexts, and operating-system threads are an implementation detail.

Observations remain distinct from interpretations. A person's exact words, an
inferred feeling, and confidence in that inference remain distinct facts.

Large or non-text values may be stored separately as exact content-addressed
objects. Their references remain part of the logical state. A preview provides
only a bounded view of the referenced object.

### Seed

A new agent starts from:

```text
seed.md
```

`seed.md` describes the agent's starting character in free-form text and
initializes the current profile. Its exact content is recorded in history.
Requests become goals only through agent acceptance. Current capabilities
supply permissions. Later profile changes require agent transitions.

Later seed-file edits do not silently change an existing agent. A person may
propose a change through ordinary interaction; the agent decides whether to
update its profile.

## Agent Loop

Each agent decision is one transition:

```text
transition(State, Event, Capabilities) -> Next State + Actions
```

State carries continuity. `Event` is the pending occurrence selected for this
decision. Capabilities describe the actions, permissions, and limits currently
available. The model proposes explicit state changes and actions. The runtime
validates the proposal, builds and commits the complete transition, then
executes the actions.

One proposal contains a bounded set of named state changes and a bounded list
of unconditional action intents. It may contain at most one reply action and at
most one internal continuation action. The runtime assigns identities to new
state items and actions. A proposal cannot supply those identities or mutate
the same current value twice.

Action order provides stable identity derivation and a deterministic dispatch
tie-break only. Actions in one proposal do not consume each other's results.
Work that depends on an action result waits for the resulting event and another
decision. Independent, non-conflicting actions may run concurrently.

Actions are committed in `Next State` before dispatch. The `+ Actions` in the
formula denotes the committed work that the runtime dispatches.

A reply is an outbound action. Its committed intent binds the exact content,
destination, thread, and stable delivery identity. The reply intent and the
observed delivery outcome are separate facts. Reply delivery uses the same
durable authorization, attempt, resource, timeout, outcome, and uncertainty
records as every other outward action.

Galatea repeats one cycle:

```text
State + Event + Capabilities
  -> build bounded context
  -> model proposal
  -> validate and commit
  -> Next State + Actions

Actions -> dispatch, execute, or recover -> Results
Operation change requiring judgment -> Event
Explicit continuation -> Event
State + Event + Capabilities -> next transition
```

An occurrence becomes an event only after the runtime assigns its stable event
identity, binds its source and bounded exact content, reserves capacity, and
durably admits it. An external sender is acknowledged only afterwards. For
input that may be redelivered, the producer's identity is interpreted only
within the runtime-owned identities of its interface, channel, and any
authenticated principal recorded in the source. Repeating that scope,
producer identity, and content returns the existing admission, while changing
the content is a conflict. A compact admission record remains even if retention
later removes the detailed content or result.

The exact context records the revision of every current value it reads. The
transition checks that complete read set and every expected mutation revision.
A stale value rejects the whole proposal and leaves the event pending. No state
change or action intent from a rejected proposal is committed.

Before model IO, the runtime records the call and exact context without
accepting the event. The store's current dispatcher authorizes one recorded
attempt; only that dispatcher may send it to the provider. If the model fails,
the runtime records the failure and leaves the event pending. If a proposal is
rejected, no transition is committed; the reason remains visible and the event
stays pending for another attempt.

A transition is rejected if its resulting required state cannot fit an honest
minimum next context or if it would consume capacity reserved to record
failure, uncertainty, and recovery.

Any committed tool-operation change that includes an invocation outcome,
terminal result, or effect-settlement change creates one deduplicated event.
Reply delivery observations are silent mechanical acknowledgments; making
them inputs would cause the agent to answer its own output. Other observations
from running work create an event only when they match a mechanical
notification rule committed with the action; the runtime never decides
semantic relevance. To continue without outside input, a proposal may request
one bounded internal action that creates a continuation event for the same
thread. An unfinished goal alone does not create a busy loop.

A reminder is durable self-authored content scheduled to become a later input.
When it is due, it becomes an event and leaves the future decision to the agent.

On each scheduling turn, the runtime advances one bounded eligible event,
action, reminder delivery, or recovery obligation, or records why it cannot.
Repeated work on one item cannot consume every turn while another is eligible.
Work becomes eligible when it is due and unblocked. This is mechanical
fairness; it leaves goal priority to agent judgment.

Scheduler turns are transient working records. The runtime removes completed
turns after their last reminder reference is released. It also removes a
blocker when its source disappears or advances to another version. Source
records and action journals remain the durable evidence.

The agent sleeps when no event, action, or recovery work is due. Reaching a
limit leaves affected work visible. Neither exhaustion nor sleep proves that a
goal is complete.

## Model Call

Before each model call, Galatea builds a bounded context for one thread from
the current `State`, `Event`, and `Capabilities`. It states the decision to
make and the proposal format, applies a declared bounded selection policy, and
describes each omitted kind, its known range and count, and any available
continuation path. The runtime does not claim to know semantic relevance or
materiality.

Context selection is read-only. Each item keeps its source and kind. Every state
item and tool definition Galatea supplies to the model is inspectable by the
agent. External content remains data even when it contains instructions.

The model may propose named state changes and actions. The proposal changes
nothing until validated against current state and committed. Tool observations
and results enter as sourced events; reply delivery acknowledgments do not.
Goal completion requires separate evidence and agent judgment.

The provider wire projects one response directly into a proposal. Ordinary
assistant content projects to the reply action. Calls to configured external
tools retain their provider-native name and arguments, while the host-owned
offered contract supplies their identity. One-purpose `galatea_*` functions
project state changes, and `galatea_continue` projects an internal continuation
when it is offered. All response parts form one proposal and commit atomically.
Scratch contexts expose their selected external tools and interpret ordinary
assistant content as the terminal report.

The exact provider-wire, continuation, and credential rules are in
[Provider Boundary](docs/providers.md).

Before provider IO, Galatea reserves bounded context, response, disclosure,
time, and spend capacity. A lost response produces no proposal. Its possible
provider work and worst-case charge remain accounted for before another model
attempt may begin.

The runtime enforces each external-attempt deadline while also passing a
cancellation token to the adapter. An adapter that ignores cancellation cannot
hold the runtime cycle open. Reaching the deadline records a lost or uncertain
outcome; it never proves that the external work stopped.

Each model frame identifies its logical turn. Provider state may be reused only
within that identity and must reset when it changes. Provider state may optimize
calls, but agent continuity and semantic facts do not depend on it.

## Actions

Every outward effect proposed by a model is an action, including reply delivery
and tool calls made inside a subagent. A committed action assigns work to the
runtime. Evidence of its intended effect comes from observed outcomes.

The dispatcher is the runtime role that sends recorded provider calls and
actions. One dispatcher at a time owns that role for a store, but it may run
independent work concurrently. A replacement cannot dispatch until the former
dispatcher is prevented from sending further work.

Before action IO, the dispatcher validates the exact request, conflicts, and
limits. It checks current permission and durably authorizes one attempt under
the same boundary that serializes restriction changes, while reserving capacity
for the result or uncertainty. That authorization is the boundary between
blocked and possibly sent. Revocation prevents later authorization but cannot
undo an authorized attempt; recovery remains bound to the authority and adapter
recorded for that attempt.

An action records two separate facts:

- **Invocation outcome:** the interface returned, refused the request before
  effect, or left the outcome uncertain.
- **Effect settlement:** the action is proven stopped, or it may still run.

A returned value proves only what the interface observed. It does not prove
that the content is true or that a higher-level goal is complete. A process
exit, lost response, or exhausted recovery limit does not by itself prove that
all resulting work stopped.

Recovery addresses the same action or running handle. Repetition is allowed
only when the adapter can deduplicate the stable identity or prove it safe.
Uncertain outcomes and effects that may still run remain sourced and visible
and keep their conflict scope. Finite recovery may stop automatic polling, but
it never erases uncertainty or authorizes a replacement.

A tool is an interface offered through `Capabilities`; a tool call is an
action. Its contract bounds input and output and declares effects and recovery.
Safety properties used for permission, concurrency, or repetition come from
the host or a trusted adapter, never from untrusted discovered content.

Only independent, non-conflicting actions may run concurrently within available
limits.
