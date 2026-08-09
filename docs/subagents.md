# Subagents

`subagent` is a baseline tool. It provides an independent bounded model context
for parallel investigation, independent review, and delegated work without
loading all intermediate material into the caller's finite context. An
individual call may still be refused when current model, tool, or resource
limits cannot support it.

The calling agent uses this capability when the expected benefit repays
coordination cost.

Threads continue work within the same agent and may update its shared state.
Subagents return evidence from isolated contexts. The calling agent retains
task authority and decides how that evidence changes its state.

## Orchestration

The calling agent decides what to decompose, which subagents to start, steer,
or cancel, and how their reports change the next decision. Goals and memory
retain longer-lived intentions. The runtime owns dispatch, handles, limits,
conflicts, event delivery, and recovery.

Galatea has no required workflow object or task graph. The calling agent
reconsiders the next step after each event. A stable repeated procedure belongs
in a skill, script, or specialist tool.

## Scratch Subagents

A scratch subagent receives:

- one bounded initial prompt and any bounded messages sent while it runs;
- selected source material or exact references;
- a limited tool set and environment;
- finite model, tool, time, and output limits.

It returns a sourced result to the calling agent and then ends. The runtime
builds its context from the material and capabilities listed above. The
caller's profile, goals, memory, permissions, and authority over state changes
stay with the caller.

Each child model call is recorded and sent through the store's current
dispatcher under the child's own context and limits.

The caller's runtime records each tool call proposed inside the scratch context
as an ordinary action with its own stable identity, exact request, authority,
result, and recovery state. Its authority is the intersection of the host's
child configuration, the subset selected by the caller, and current host
restrictions. The action remains recoverable if the child or its final report
is lost. Its result returns to the same scratch context. The sourced report or
a visible subagent failure becomes a caller event.

The report provides sourced evidence. The caller evaluates it before accepting
a fact or completing a goal.

### Implemented Scratch Boundary

The implementation represents a scratch subagent as a dedicated child
thread in the caller's store. This is a persistence choice, not shared model
state. The child model adapter receives only the explicit initial material,
child history and current event, the configured scratch environment and working
directory, finite limits, and the selected tool publications. The caller's
profile, goals, memory, working directory, and capability set are not projected
into that model context.

The action that starts a child deterministically owns its stable handle. Each
steer or cancel command is also keyed by its committed action identity, so
recovery reopens the same record. A child tool request is committed as an
ordinary action on the child thread. It keeps its own authority decision,
attempt, result, conflict scope, and recovery state after the child reports or
stops.

Terminal delivery has two durable steps. The runtime first records exactly one
completed, failed, lost, or cancelled child result. It then settles the original
start action with that same evidence, which creates the caller event. Recovery
repeats only the settlement check. It cannot create another child or duplicate
the caller event.

Cancellation is observed at a child turn boundary. Before recording a cancelled
terminal result, the runtime closes any recorded but uncommitted child model
call. A call not yet sent is recorded as not started. An authorized call with no
response is recorded as lost at worst-case usage. A returned but uncommitted
decision is discarded. No case starts a replacement call. Actions already
committed by an earlier child turn keep their recorded state and are not claimed
to be undone.

## Persistent Agents

A persistent agent is a separate agent with its own state, history, goals,
memory, tools, and reminders.

Communication between persistent agents is ordinary messaging. Each message is
an event in the receiving agent's state. Shared files or credentials do not
create shared memory or permission.

### Implemented Peer Boundary

The host may bind a peer alias to one absolute agent directory. The model can
select only that alias and bounded message content. It cannot supply a store
path, discover another store, or grant peer authority. At startup, the host
resolves each configured directory to one receiver agent identity and binds the
receiver configuration and admission limits to the sender's tool contract.

Sending a message is an ordinary mutating action. Its committed `ActionId` is
the stable upstream identity at the receiving ingress. The receiver admits the
message through its normal event boundary, authenticates the source as the
configured sender agent, and targets its own default thread. Repeating the
same delivery returns the existing receiver event. Reusing that identity with
different content conflicts instead of replacing the event.

The two stores remain independent. No receiver profile, goal, memory, tool,
credential, or capability enters the sender context, and no sender state enters
the receiver beyond the explicit message and authenticated source identity.
An outage, receiver replacement, or admission failure after dispatch leaves the
sender invocation uncertain. Recovery repeats only the same delivery identity.
A later receiver observation may prove that no work remains, but it does not
rewrite the original invocation as returned.

## Tool Lifecycle

The `subagent` tool starts, sends input to, or cancels one bounded separate
context. Each operation follows the common tool lifecycle. Before launch,
Galatea records:

- a stable call identity;
- the exact prompt and selected references;
- the model, tools, environment, and limits;
- the resources and external effects that may conflict.

A confirmed running subagent has a stable handle. Its completion, failure, or
loss becomes a new event. Recovery reconnects to the same subagent when the
adapter supports it and never starts a replacement only because a response was
lost.

Additional input addresses the same running handle. It cannot silently replace
the subagent's model, tools, environment, authority, or limits.

Cancellation asks the same identified subagent to stop. It blocks new work but
does not prove that already started actions were undone.

## Parallel Work

Subagents may overlap only when:

- each can finish from currently available inputs;
- their effects are read-only, isolated, or have disjoint conflict scopes;
- aggregate model, tool, time, and storage limits are available;
- each result is checked against current state before use.

Use serial work when conflict information is missing.

Evaluate when subagents improve answer quality, elapsed time, context use, or
cost after coordination and recovery failures are counted. The tool remains a
baseline capability even when a particular workload should stay serial.
