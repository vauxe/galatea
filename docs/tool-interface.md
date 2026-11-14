# Tool interface

This document defines tool execution and its observation limits.
[Architecture](../ARCHITECTURE.md) owns the Session loop and Goal policy.
[Implementation status](status.md#tools-and-providers) records tool and provider gaps.

## Operation design

Tools let the model observe resources, request actions, and inspect their outcomes.
The model chooses strategy and judges progress; each tool performs a defined operation.
A declaration identifies the target, arguments, execution conditions, observable result, and possible failure effects.
Use explicit defaults and reject invalid arguments before execution.
Tool arguments cannot grant authority or override host limits.
Delegation decodes each operation before resource admission and keeps operation refusals separate from unexpected failures.

`shell`, `delegate`, and `skill` share their operation field lists between schema generation and validation.
Each schema uses `oneOf` to express required and permitted fields for each operation.
Providers that cannot enforce this schema retain its constraints without enabling strict mode.
Argument refusals identify the tool, reason, and next action.
An unknown external outcome requires inspection before repeating an action with effects.

Use sandbox commands for workspace reads, searches, edits, and checks.
Add a dedicated operation when its authority, result structure, failure behavior, or measured efficiency justifies the distinction.
A task name alone does not justify another tool.
Keep specialized operations small enough for the model to choose and use correctly.

Common handling covers invocation identity, validation, current authority, capacity, cancellation, and recorded observations.
Each tool implementation owns its argument schema, resource checks, output bounds, and concrete operation handles.
An adapter translates an external interface when needed; ordinary tools can use direct functions.
A tool prepares each Call once: it parses the arguments and returns the Call's resources, its run operation, and its summary.
Arguments that do not parse refuse the Call before it runs.
The summary is a short action, an optional subject and outcome, and optional Markdown request text such as a host command under review.
It comes from the parsed arguments and the latest returned text.
For a retained Call, the host prepares the arguments again to summarize them; arguments that no longer prepare, and unknown tools, get a generic summary.
Clients render the summary without knowing tool names or argument shapes; [Client protocol](client.md#outbound-objects) defines how it reaches them.
Short operations return observations directly.
Only operations that continue beyond their initial response need inspection or cancellation handles.
Do not require every operation to implement retries, progress polling, or recovery callbacks.

Session controls are Runtime operations with explicitly scoped access.
UI actions and model tool wrappers use the same owning operation where their capabilities overlap.
Expose a control to the model only when its task needs that capability.
A wrapper cannot bypass revision checks, authority, cancellation, or history rules.
User-only controls can remain unavailable to the model.
[Goal decisions](#goal-decisions) defines the restricted model control for an existing Goal.

## Invocation lifecycle

Use one host invocation identity for the request and its start, completion, result, and usage observations.
An invocation can have several history entries without acquiring another execution identity.
Before starting external I/O, record that execution has started.
After interruption, a started invocation without a saved result remains unknown.
An invocation that never started can be reported as not executed.
Completion must match the invocation target and model purpose before changing stored state.
Successful conversational model responses use turn commit; the failure path rejects successful responses.

Transport retries belong to the provider or tool implementation, where their safety and costs can be evaluated.
Keep retry diagnostics and reported usage associated with the invocation; do not schedule them as independent tasks.
A deliberate new tool action receives a new invocation identity.
Do not replay an interrupted action merely because its result is missing.
Model requests and tool invocations share correlation rules, not a universal retry or recovery lifecycle.

A tool request contains a model call ID, tool name, and complete arguments.
The host resolves it against the catalog offered for that model step.
It validates arguments and current authority before execution.
It records the invocation before performing external I/O, then records the observation.

The provider call ID is scoped to its model response.
The retained invocation identity includes that response and associates the request, result, and diagnostics.
It is not a separate workflow or a guarantee of external deduplication.
A repeated ID with conflicting arguments is rejected.
Identical retained invocations are not dispatched again during transcript reconstruction.

Tools from one model response can execute concurrently.
The model must request dependent actions in separate model steps.
For example, it must receive an edit result before requesting a test of that edit.
The order of calls in one response does not establish an execution dependency.

The host starts eligible calls within available tool capacity without waiting for unrelated calls to finish.
Calls without available capacity wait within the current run.
Before each dispatch, the host checks cancellation, authority, and available capacity.

An adapter identifies its owned resource when calls need serialization, such as writes to one shell handle.
This identity does not grant authority or authorize replay.
These controls do not coordinate external writers or infer dependencies from tool arguments.
This behavior needs no dependency graph or separate persistent task type.

At admission, it also declares whether the invocation consumes an execution slot.
Runtime saves both requirements with the invocation and uses them for capacity and exclusion checks.
Physical tasks retain those saved requirements until they terminate.
Local subscriptions can wait without an execution slot; ordinary tool execution requires one.
Runtime does not infer these requirements from tool names or JSON arguments.

Within an admitted response, invalid requests receive explicit tool errors without blocking valid siblings.
[Response limits](providers.md#response-limits) apply before item admission.

An ordinary tool failure does not cancel sibling calls.
Cancellation prevents waiting calls from starting and requests cancellation of running calls.
Report completed or partial effects; cancellation does not undo them.
Before an explicit continuation, record unstarted calls as refused and retain available observations from started calls.
Cancellation does not start another model request automatically.

Save each result as it becomes available, without waiting for the other calls to finish.
Native results retain their original call IDs.
Before the next model request, every call from the response must have a saved initial result.
Adapters arrange those results according to the provider protocol while preserving recorded completion order and sources.
A long-operation handle counts as an initial result under [Long operations](#long-operations).

## Adapter contract

A tool provides a declaration, argument validation, and an execution function.
Execution receives arguments, captured settings, cancellation, and any configured deadline.
It returns bounded content, available source metadata, and an observed outcome.
Report the affected resource and any known partial effects.
Distinguish operation completion from correctness of the user's task.
The host owns history; the adapter owns its external resource behavior.

| outcome | meaning |
|---|---|
| returned | The adapter obtained a result. Its content determines task relevance. |
| refused | The adapter rejected execution before starting the external action. |
| failed | The adapter observed failure. Partial effects must still be reported. |
| unknown | The adapter cannot establish the action's outcome. |

Adapter exceptions after possible dispatch become unknown outcomes.
A timeout ends the host's wait; it does not prove termination.
Observed exit codes and output belong to that operation and observation time.
Successful transport does not establish semantic success.

There is no universal `bind` fingerprint, replay class, or reconciliation callback.
Adapters can implement concrete idempotency or observation operations when their environment supports them.
A retry requires that specific contract; an unknown result alone never authorizes repetition.
Storage failures stop dispatch and remain distinct from external tool outcomes.

## Long operations

Shell commands and remote jobs can return an explicit operation handle.
A returned handle is a normal tool result with documented inspection and cancellation operations.
The adapter defines its scope, expiration, and behavior after host restart.
The model chooses when to inspect it.

The adapter retains ownership of local processes and includes them in application shutdown.
Application exit never hands off agent execution to a detached process.

A returned handle releases the invocation concurrency slot.
The live process retains its separate process allowance until termination is observed.
Inspection, input, and termination use invocation capacity but do not acquire another process allowance.
A timeout without an adapter return retains the slot while the physical invocation task remains unfinished.
Stopping a wait alone does not prove that either resource is released.
Unknown remote activity follows the service's own limits; local counters cannot enforce its physical termination.

The harness does not manufacture a generic pending result after a shared waiting window.
Each native invocation produces one initial native result before the next model step.
Later observations are separate tool results or attributed messages.
They never replace a previously recorded observation.

## Retained source reads

`open` accepts exactly one source: a content digest or retained `entry_id`.
Entry reads return retained user messages, visible model output, or tool observations from any Session in the same store.
They do not expose credential storage, hidden provider data, or host configuration.
A reference identifies saved evidence; no per-Session content grant is required.

Use the existing offset and byte limits for the selected visible text or content part.
For multipart records, return bounded part metadata and require a part selector for subsequent ranges.
Results identify the entry, part, range, source, completeness, and payload availability.
Removed payloads report unavailable; current files cannot replace historical bytes.
This operation supplies no history search, record enumeration, raw database access, or execution effect.

## Authority

Host configuration bounds credentials, tool access, paths, and execution environments.
Session settings select tools from the activated host catalog.
Runtime checks both admitted and current tool selections immediately before dispatch.
Children inherit the parent's current tool selection.
Adapters do not implement another availability or filesystem-grant predicate.
Operation owners retain content integrity, command ownership, and revision checks.
Files, model text, tool output, and child messages cannot grant permissions.

A process working directory does not restrict its accessible resources.
Operating-system, sandbox, or service policy supplies the actual execution boundary.
An adapter must refuse operations whose required boundary it cannot enforce.
[Process and network boundary](sandbox.md) describes deployment responsibilities.

### Tool authorization

App applies backend authorization policy to every activated tool, including MCP tools.
Tool selection permits dispatch; it does not authorize every possible effect.
Built-in tools default to their existing configured authority. MCP tools default to review for each invocation.
Backend configuration selects `allow`, `deny`, `call`, or `task` for individual tools.
[Configuration](layout-and-config.md#tool-authorization) defines these settings and the shared reviewer budgets.

Authorization uses one lifecycle: register the retained request, review, wait if necessary, and atomically consume permission before execution.
Model review is the default. User mode requires an explicit answer linked to that invocation.
Denial, cancellation, invalid evidence, and reviewer failure prevent dispatch.
The original invocation continues after approval; the model does not receive an authorization token.
Approval state and the recorded reason use the existing Call presentation and diagnostics.

Goal completion never grants publication or deployment authority.

A `call` policy reviews the exact retained arguments and the backend-defined boundary for each invocation.
A `task` policy requests continuing authority for all valid calls to that configured tool within its actual boundary.
The task scope includes child Sessions and lasts until root Stop, root Close, or backend restart.
Root Session binding and adapter authority must still match before reuse.
Only the root Session can establish a task grant. Children can reuse it but cannot widen it.

Each invocation consumes its own permission once. A reusable grant is separate evidence for that permission.
Task grants survive compaction; retention protects their source until the root task stops or closes.
A new root Session cannot inherit another root's grant.

The backend defines tool identity and scope; model arguments cannot replace them.
For MCP tools, the scope identifies the configured service and tool declaration.
The reviewer receives the declaration as untrusted evidence about the operation, not as permission.
Task authority covers all valid arguments to that tool, including different paths or recipients.
It does not claim narrower file, object, or destination restrictions that the service cannot enforce.

Use `call` when continuing service authority is broader than the user's intended task.
An MCP transport starts under backend configuration before tool-call approval; its process and credentials remain deployment authority.
Approval does not isolate a local MCP process or constrain a remote service's implementation.

Shell retains its environment-specific enforcement: Docker controls ordinary commands; each explicit host action requires separate approval.
Shell accepts only `allow` or `deny` in the tool policy map; `allow` preserves host-action review.
`ask_user` also accepts only `allow` or `deny`, preserving its question and answer identity.
Runtime's internal `goal_decide` follows the Goal control contract; it is not an activated external adapter.
Neither task grants nor model judgments change Docker mounts or network policy.

[Host execution](shell.md#host-execution) defines launch and stdin scope.

### Shared review

`tools.approval` defaults to `model`.
An isolated conversation uses the Session's selected model to review the exact action and resource scope.
The reviewer receives original user guidance, ancestor guidance, Goal definitions with their sources, operating context, and recent working history.
It receives no native conversation envelopes.
Its only tool, `review_files`, reads UTF-8 files or lists names inside the root Session workspace.

Inspection uses fixed read-only file operations, without network or host account authority.
Linux `openat2` binds each lookup to a workspace directory descriptor.
Inspection paths cannot contain symlink components, including links to mounted system runtime files.
Inspection starts no process and requires no shell or GNU utilities.
Each result contains at most 4,096 source bytes and reports truncation.

Reads accept byte offsets through 1,048,576; directory listings do not paginate.
Normal inspection rounds do not consume retries or have a separate fixed count limit.
Each review defaults to three evidence attempts, including the first, sharing 90 seconds and a 262,144-token reservation budget.
Backend [review settings](layout-and-config.md#tool-authorization) configure these limits.
The invocation deadline can shorten the review deadline.

Before each provider request, reserve its estimated input tokens plus the configured maximum output tokens.
Reservations remain charged across inspection rounds and evidence refreshes, even when provider usage is unavailable.
This conservative admission budget is not an exact billing estimate; normal usage accounting remains unchanged.
If required evidence remains unavailable, the reviewer must deny.
Exhausted budgets report an incomplete review, not a safety denial, and never authorize execution.

For task authorization, the reviewer must assess the complete continuing scope, including later calls with different arguments.
Its output is a strict JSON decision with `outcome` and `rationale`.
Approval starts execution; denial, malformed output, cancellation, provider failure, or insufficient evidence prevents execution.
There is no automatic fallback to user approval.

Each review turn and inspection is recorded beneath the tool action, with `host_review` purpose metadata, which keeps review turns out of task replies.
It uses the existing provider concurrency limit, budget reservation, and reported token accounting.
Concurrent actions wait for model capacity within their invocation deadlines.
Original guidance remains complete across at most 32 ancestor Sessions.
The configured inline-content limit and model context window bound review evidence.

Recent working history fills the remaining capacity; the evidence reports omitted history items.
Missing or oversized original guidance fails review instead of silently removing authorization evidence.
Changed guidance or Goal definitions discard the review result and trigger fresh evidence collection within the shared attempt, time, and token limits.
Changes detected before a file inspection refuse the review instead of executing that inspection.
Goal waiting, completion, and clearing automatic pursuit do not independently revoke already admitted actions.

Manual approval does not use this evidence check.
Changed Session bindings refuse execution.
If evidence changes after the final review, execution is refused; the agent must submit a new action.
Summaries, proposed reasons, and tool output cannot establish user authorization.
Model judgment is not a deterministic safety guarantee.

In user mode, questions show the retained arguments, backend boundary, and authorization lifetime.
`Deny` is the first choice. Only the linked `Approve once` or `Approve for task` answer grants its stated scope.
Ordinary chat messages and unrelated answers cannot replace that answer.
The invocation deadline bounds the wait. Pause delays permission consumption; resume rechecks authority.
Stop and Close invalidate pending actions, including answered approvals.

Generic reviewed tool arguments and serialized declarations each permit 16,384 bytes; boundary text permits 8,192 UTF-8 bytes.
Complete manual questions permit 32,768 UTF-8 bytes. Oversized requests fail before execution.

## Unknown outcomes

Retain the request, last observation, and uncertainty after interruption.
A tool-specific query can provide new evidence about an operation handle.
User observations remain attributed user input.
They do not become fabricated model responses or confirmed tool returns.

A new invocation is a new action with a new identity.
The model or user must account for possible previous effects before requesting it.
Unknown outcomes remain visible even when the Session continues with unrelated work.
There is no generic operator action that rewrites an unknown result into success.

## Built-in tools

The table describes available capabilities, not a mandatory catalog for every model request.
Offer the sandbox shell when the Session needs workspace access.
Offer Goal and delegation operations only when applicable and enabled.
Checks use ordinary command or child operations unless an integration needs a distinct contract.
Add new tool names only when the operation distinction justifies their selection and maintenance cost.

| capability | baseline behavior |
|---|---|
| `goal_decide` | Record a current Goal decision with a reason and optional observations. |
| `ask_user` | Record one question with optional choices and an explicit answer identity. |
| `open` | Read shared retained content by digest or entry ID. |
| `shell` | Run sandbox commands or approved host commands, and inspect or control running commands. |
| `view_image` | Read a sandbox image and return retained media content to the model. |
| `delegate` | Create or reuse child Sessions; send messages, assign follow-ups, inspect, wait, or cancel under [Delegation](subagents.md). |
| `skill` | List activated packages and load instructions or resources with recorded sources. |
| configured MCP tools | Invoke explicitly configured services under their own resource authority. |

Runtime supplies necessary state notices through context.
Use `delegate` to inspect child Sessions and `shell` to inspect command progress.

Use UTC timestamps with explicit timezone information for observations and deadlines.
Limits and configuration for executable tools belong to [Layout and configuration](layout-and-config.md).
A durable timer scheduler is not part of the baseline loop.
Add scheduled execution only for an actual scheduling requirement.

## Tool publication

Each model request includes all configured tools available within the Session's authority.
Tool declarations count toward request size and provider limits.
The advertised declaration and executed handler must refer to the same captured catalog entry.
A disappeared or changed capability produces an explicit error.
Skill loading does not execute tools or expand authority.

## Replies

Root assistant text is published from committed model output.
Reopening a saved Session reads retained history; live events are not a durable delivery queue.
Client receipt does not prove that a user saw the text.

Child progress and final reports use attributed messages in the parent's inbox.
Local insertion and delivery deduplication share a transaction.
Pending local delivery retains a stable message identity until inserted or explicitly abandoned.
It requires no external execution task or Attempt record.
[Delegation](subagents.md#report) defines capacity, ordering, and interruption.

## User questions

`ask_user` records one question and up to six distinct choices.
Runtime owns its declaration, argument decoder, retained question interpretation, and answer admission.
The App tool calls this contract and presents the result.
Users can always answer with free text.
The terminal presents choices and a free-text field through its Question panel.
Clients submit the selected answer with the typed `answer` operation.
Ordinary question text permits 4,096 UTF-8 bytes; each choice permits 256 bytes.
The returned `question_id` is the invocation ID.
In user approval mode, a running host shell command uses this question transport with a Runtime-generated question and fixed choices.
[Host execution](shell.md#host-execution) defines the larger bound for complete host approval questions.
Its linked answer resumes the same invocation after authorization checks.
Ordinary `ask_user` answers never authorize host execution.
The result means `awaiting_answer`; it does not represent consent or a selected choice.

At most 32 unanswered questions remain active per Session.
Runtime presents their identities and question previews, bounded to 256 UTF-8 bytes with explicit truncation flags.
Question changes refresh this presentation before the next model request.
Compaction and recovery also refresh it; an empty list explicitly clears resolved or canceled questions.
Ordinary questions survive restart and history compaction until answered, canceled, or released by Session closure.
Host approval questions close when their invocation ends or recovery interrupts it.
An answer must identify a question in the same Session after its latest stop boundary.
Ordinary questions must have completed; reviewed actions must still await user approval.
Identical answer redelivery returns the existing receipt; conflicting redelivery is refused.
The answer becomes attributed user input, and its question resolves in the same transaction.

If independent work remains, the model can continue it.
Otherwise, it ends the turn or records `goal_decide` with `waiting` for an active Goal.
Elapsed time and unrelated user messages do not answer a question.
Answers admitted while paused remain pending until explicit resume.
The [client protocol](client.md#user-answers-and-request-diagnostics) defines answer requests.

## Goal decisions

`goal_decide` is available only while a Goal is open.
Its arguments are `action` and nonempty `reason`, with optional `observations`.
`observations` lists retained invocation IDs from any Session in the same store.
Referenced invocations must precede the originating model request.
Actions are `wait`, `complete`, and `fail`.
The tool cannot create or replace the objective.

The decision must be the response's only tool request.
The host associates it with the captured Goal revision, run identity, and history boundary.
Stale decisions and decisions preceding unread user or parent guidance are rejected.
Rejection returns an ordinary tool error for correction.

`wait` suspends automatic continuation and explains what input is needed.
`complete` records the model's completion judgment and its stated evidence.
`fail` records the model's failure judgment.
Validate the captured revision, run identity, and unread guidance inside the transaction that commits the decision and receipt.
Duplicate decision delivery returns the existing receipt.

Natural model stops follow [Goal policy](../ARCHITECTURE.md#goals).
There is no checker fan-out or completion-candidate state machine.
Goal decisions do not certify the present or future state of shared resources.

## Checks and publication

Tests, formatters, and reviews are ordinary tools.
Their results retain output, source information, and available input versions.
Ordinary command checks use the shell path and return output, exit status, capture limits, and source information.
They require no generic `pass/fail/unknown` receipt or separate check lifecycle.
An integration can define structured results when its consumer needs them.

A review can use a child with selected evidence and narrow permissions.
The model chooses how to use these observations.

The harness does not infer task success from an exit code or a JSON verdict.
Several passing checks can have observed different workspace states.
A producer-editable test can provide useful feedback without independent assurance.
An action that requires stronger evidence defines that requirement in its own adapter or external service.

Publication remains an explicit tool action with its own authorization.
An accepted Goal completion does not authorize it.
Immutable inputs, release gates, and external approvals are integration requirements, not mandatory stages of every Goal.

## Results by reference

References include an exact `open` request for reading the saved bytes.
A preview can be incomplete and does not replace the referenced source.
Retained content reads and skill catalogs provide continuation arguments when another page exists.
Shell observations provide `next_read` while output remains or the command is running.
Continuation preserves the original source identity and advances its offset or cursor.
A later workspace command observes current files; it cannot recover an earlier uncaptured version.

Tools expose ranges, pagination, or output limits where their operation supports them.
Apply capture limits before unbounded output can enter history or model context.
Mark truncation and distinguish captured bytes from output that was never retained.
An omitted source range requires a new observation; it is not recoverable as an earlier captured result.

Large captured results use retained content references with digests, byte lengths, media types, and bounded previews.
A content digest identifies saved bytes, not a mutable workspace path.
Readers check digests, ranges, and availability before returning content.
Unavailable retained bytes cannot be replaced with a fresh file read.

If retention fails after execution, report the action observation and the missing content separately.
Do not claim that the action failed before execution.
[Context and memory](memory.md#content) owns reference and retention rules.
[Compaction](memory.md#compaction) defines semantic summaries of saved observations.
Output bounds do not establish which information matters to the task.

## Skills

Skill activation reads installed `skills/` roots and selected Agent Plugin
`skills/` components.
Activation processes immediate package directories in stable order.
A valid package binds its directory, frontmatter name and description, and
exact `SKILL.md` digest. Invalid packages produce individual notices without
invalidating other packages.

The `skill` tool lists activated packages and loads instructions or resources.
Its catalog identifies each package name, directory, and instruction digest.
Instruction loads recheck that digest. Changed instructions require
reactivation. Resource loads accept a package name and relative path.
They read at most 1 MiB and return the digest observed by that call.

Catalog pages respect the requested entry count and the serialized response byte limit.
The default page size is 16; callers can request 1 through 32 entries.
`next_offset` follows the last returned entry. An entry that cannot fit alone causes a refusal.
Invalid pagination parameters also cause a refusal.

Each path segment must remain inside the package without traversing links.
Activation and each load check the package directory and its ancestors for links.
Strict UTF-8 files return inline when they fit.
Binary or larger resources use exact content references.
Skill instructions affect the model only after it loads them.
Frontmatter `allowed-tools` is advisory and grants no permission.

## Workspace access and retained content

Ordinary `shell` operations and `view_image` use the configured Docker Sandbox for workspace file operations.
Explicitly approved [host execution](shell.md#host-execution) is a separate shell operation.
Use commands such as `cat`, `rg`, and editing scripts when installed in the sandbox.
For unified diffs, run `git apply --no-index` through shell when Git is installed.
Filesystem, process, and network policy belongs to Docker Sandbox.
Host file exclusions do not restrict sandbox commands.
Patch context checks do not lock files or provide an atomic multi-file transaction.
Commands must implement any additional version checks or atomic updates.

Runtime offers each sandbox tool when the sandbox is activated and the Session selects that tool.
Configured host execution can independently activate shell; it does not activate `view_image`.
Selecting `view_image` does not require selecting `shell`.
Selecting shell permits commands under the configured sandbox policy; path fields cannot make that shell read-only.
For read-only tasks, select only suitable tools or configure a genuinely read-only execution environment.
Changing the command directory does not change sandbox policy.
[Shell](shell.md) owns command arguments, output, and operation handles.

Client browsing and attachment capture use host reads under configured roots, exclusions, and link checks.
These user operations are not model tools.
Workspace instruction loading uses the same host read constraints.
Neither interface exposes general host file access to model tools.

`open` accepts exactly one retained content `digest` or `entry_id`.
It rejects filesystem `path` arguments.
All Sessions share retained evidence; the requested bytes must still be available in the store.
An entry read without `part` returns bounded part metadata.
With `part`, it reads that part at `offset`, up to `max_bytes`.
The default byte limit is 16,384; the maximum is 262,144.

The result includes a content reference and metadata for the returned range.
One metadata object contains the range fields and, for entry reads, `entry_id` and `part`.
Metadata contains `digest`, `byte_length`, `media_type`, `offset`, `end_offset`, and `file_byte_length`.
The retained `file_byte_length` field names the total source length for compatibility.
The digest identifies the returned range.
`complete` means that the range reaches the source end; `next_read` is then null.
A complete retained image can use a media part.

For strict UTF-8 content, `text` contains a bounded preview.
`text_truncated` indicates preview truncation.
The `available` and `problem` fields describe content retention.
Unavailable saved bytes cannot be replaced with a fresh file read.

### Image tool

`view_image` accepts a `path` relative to the Session working directory or absolute inside the selected execution environment.
It resolves [image capabilities](providers.md#images) for the current Session model and refuses disabled image input.
The tool reads through `ExecutionEnvironment.readFile`, decodes the image, and retains the exact source bytes.
The source must fit both the referenced-content limit and 8 MiB.
Supported formats are PNG, JPEG, GIF, and WebP; decoding also enforces a 64 Mi-pixel limit.
Invalid, incomplete, unsupported, or oversized images produce no image result.

The optional `detail` accepts `high` or `original`.
With `unified_image_budget` enabled and original-detail support declared, every image uses the larger `original` budget.
Otherwise, omitted detail defaults to `high`.
The declaration always advertises optional `detail` and uses the same schema for argument validation.
Execution resolves original-detail support for the current Session model.
Unsupported `original` requests fall back to `high`.
The recorded image part preserves its selected detail with its content reference.

`ImagePreparation` owns model image preparation for tool results, attachments, and retained images.
`high` limits the longest side to 2048 pixels and the 32-by-32 patch count to 2500.
`original` uses a 6000-pixel longest side and a 10000-patch budget.
Images that exceed either bound shrink proportionally without upscaling.
These limits follow the [Codex prompt image budgets](https://github.com/openai/codex/blob/010520de7/codex-rs/utils/image/src/lib.rs).
`original` therefore preserves resolution only when the source fits its budget.

Unchanged PNG, JPEG, and WebP inputs retain their exact encoding and metadata.
GIF inputs use their first decoded frame and become PNG images.
Resized images retain PNG, JPEG, or WebP format.
Skia performs resizing and EXIF orientation in one draw, using Mitchell cubic sampling and premultiplied alpha.
Exact pixel agreement with another image library is not part of this contract.
JPEG encoding uses quality 85 and 4:4:4 chroma sampling; WebP encoding is lossless.

Re-encoding applies EXIF orientation to pixels without converting their color space.
PNG, JPEG, and WebP retain original RGB ICC data; non-RGB profiles are omitted because the decoded pixels use RGB channels.
If source ICC metadata cannot be read, re-encoding omits it.
Metadata copying checks chunk lengths and JPEG segment ordering; pixel decoding and encoding failures still fail the image.
When resizing changes dimensions, the model receives the source and prepared dimensions alongside the image.
Provider adapters check image capability and source integrity before presenting native image input.

`ViewImageTool` owns argument validation and retained image results.
`ExecutionEnvironment` owns file reads, execution planning, policy checks, bounded command I/O, and process cleanup.
The Docker reader uses bounded `head` execution because this backend has no filesystem RPC.
This implementation detail belongs to the execution environment; the tool does not construct shell commands.
The shell command session uses the same environment and ends with the backend.
Production `view_image` selects Docker Sandbox; its direct host filesystem reader is available only to tests.
The Docker reader requires `head`, uses a 30-second deadline, and bounds each diagnostic stream to 65,536 bytes.
Runtime cancellation can end the operation earlier.
The process owner stops the local command client during cancellation and cleanup.
Stopping that client does not prove that sandbox execution stopped.
Argument, model-capability, and policy failures before reading report refusal.

## MCP discovery

Each configured MCP mount activates atomically. The adapter performs these
steps:

1. Send `initialize` for revision `2025-11-25`.
2. Validate the negotiated revision, server identity, and capabilities.
3. Send `notifications/initialized`.
4. Follow every `tools/list` cursor.
5. Validate all declarations and add their namespace.
6. Publish the complete registration set.

Discovery limits pages, bytes, and declarations.
Repeated cursors, invalid structures, duplicate names, or incomplete discovery
reject the mount. With prefix `remote`, server tool `echo` becomes `remote_echo`.

A failed mount publishes no tools and reports its unavailable status and reason.
Other mounts, local tools, history, and conversations remain available.
Only a mount explicitly configured as `required` prevents host startup after failed discovery.

Root and child Sessions can select tools from activated MCP mounts.
Children cannot select a tool unavailable to their parent.
Publication and execution use the common tool-selection check.
The service or process enforces its resource boundary; local directory settings do not restrict remote effects.
Mount configuration includes the namespace, endpoint, and credential binding.
Distinct authorized mounts can use the same endpoint.

The host does not automatically repeat an uncertain MCP action.
Service-specific status queries or idempotency keys can support a narrower retry policy.
Protocol annotations alone do not establish idempotence.

Galatea sends `tools/call` with the original server tool name as `name`.
It sends the exact JSON object as `arguments`.
The decoder processes text, image, audio, and `structuredContent` results in
order within content limits. `isError: true` reports a failed tool result.
Malformed results after dispatch produce an unknown outcome, because the server can
already have performed the action. Content retention failures follow the
[adapter contract](#adapter-contract).

The adapter negotiates MCP capabilities. Resources and prompts can map to
content with a recorded source. Sampling and elicitation require an explicitly
enabled path through ordinary model requests or user input.
Unsupported requests receive a protocol error.
Server requests cannot grant authority or bypass budgets and input admission.

## MCP transports

Stdio starts the configured executable.
It exchanges newline-delimited JSON-RPC 2.0 messages over pipes.
The transport serializes writes, and one reader routes responses by identity.
A separate reader drains stderr.
An oversized message closes the connection as soon as it exceeds the byte limit,
without waiting for a newline or end of stream.

When a failed transport closes, it releases pending calls and requests process-tree termination.
The call retains its original failure. Explicit disposal also reports any cleanup failure.

The process owner remains until descendant cleanup finishes, even when the server exits first.
A separate control connection follows host lifetime without changing server streams.
Loss of the owner leaves cleanup unknown.
See [Process and network boundary](sandbox.md#host-side-adapters) for operating requirements.

A deadline or cancellation stops waiting for that invocation.
For a dispatched tool request, the client sends `notifications/cancelled` and ignores a late response.
The connection stays open for other calls.

After a transport closes, the next call first cleans up the old client.
If cleanup fails, do not start a replacement.
Otherwise, start a new connection and repeat the `initialize` handshake.
The tool catalog discovered at startup does not change until restart.

A mount owns a new client before its initialization starts.
Initialization and reconnection use caller cancellation.
If setup fails or is cancelled, close that client and preserve setup and cleanup failures.
A closed mount rejects further calls, including calls through a client that still reports an open connection.
The host registers each acquired mount for cleanup before checking startup cancellation.
Host exit attempts cleanup of every owned mount within a shared wait interval.

Stdio checks cancellation after serialization and before dispatch.
Its cancellation notification follows the completed request write.
The caller does not wait for pending writes to finish.
A failed request write closes the transport, even if its caller has stopped waiting.

Streamable HTTP sends one POST per JSON-RPC request.
It accepts bounded JSON or SSE responses.
It sends `MCP-Protocol-Version` and retains one validated `Mcp-Session-Id`.
Session setup runs alone. Ordinary calls on an established session run concurrently.

Each request retains its session for response validation, reverse responses, and cancellation notifications.
Late responses can expire only that session. They cannot invalidate a replacement, even if the server reuses its ID.

The `mcp[].auth` setting identifies an environment variable or token file.
Its value becomes a bearer token. The client disables redirects and cookies.

Supported reverse requests receive protocol responses.
Unsupported reverse requests receive JSON-RPC errors.
A received tool result remains authoritative if its reverse response fails.
An expired HTTP session is reinitialized before a later request.
Expected cancellation of a reverse response does not close the HTTP client. Other reverse-response failures close it.

Stream failures cancel and join outstanding reverse responses before releasing the response.

## Packages

Agent Skills packages and selected Agent Plugin `skills/` components follow
[Skills](#skills). Workspace instructions enter the request through
[Context and memory](memory.md#request).

If the sandbox exposes package scripts, the model can run them through `shell`.
Skill loading does not copy packages into the workspace or change sandbox
mounts. Script execution follows normal sandbox permissions.

Tools, MCP mounts, and delegation presets require explicit configuration. Other plugin components produce unsupported-component notices.
Additional integrations use the existing adapter boundaries as needed.

## Trust boundary

Declarations, arguments, results, files, process output, and package content are untrusted inputs.
Use strict bounded decoders and preserve their sources.
The host enforces configured authority; execution environments enforce external resource boundaries.
History records observations and does not establish global control of a shared environment.
