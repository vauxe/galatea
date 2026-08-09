namespace Galatea.Runtime

open System
open Microsoft.Data.Sqlite

module internal Schema =

    [<Literal>]
    let identity = "galatea.agent-store"

    [<Literal>]
    let version = 1L

    [<Literal>]
    let private createMetadata =
        "CREATE TABLE store_metadata (singleton INTEGER NOT NULL PRIMARY KEY CHECK (singleton = 1), schema_identity TEXT NOT NULL CHECK (schema_identity = 'galatea.agent-store'), schema_version INTEGER NOT NULL CHECK (schema_version = 1)) STRICT"

    [<Literal>]
    let private createContentObjects =
        "CREATE TABLE content_objects (digest TEXT NOT NULL PRIMARY KEY CHECK (length(digest) = 64 AND digest NOT GLOB '*[^0-9a-f]*'), media_type TEXT NOT NULL CHECK (length(CAST(media_type AS BLOB)) BETWEEN 1 AND 256 AND length(trim(media_type)) > 0), byte_length INTEGER NOT NULL CHECK (byte_length >= 0)) STRICT"

    [<Literal>]
    let private createContentValues =
        "CREATE TABLE content_values (content_position INTEGER PRIMARY KEY AUTOINCREMENT CHECK (content_position > 0), content_id TEXT NOT NULL UNIQUE CHECK (length(content_id) = 64 AND content_id NOT GLOB '*[^0-9a-f]*')) STRICT"

    [<Literal>]
    let private createContentParts =
        "CREATE TABLE content_parts (content_id TEXT NOT NULL REFERENCES content_values(content_id), part_index INTEGER NOT NULL CHECK (part_index >= 0), kind TEXT NOT NULL CHECK (kind IN ('text', 'media', 'reference')), text_value TEXT, text_utf8_bytes INTEGER, digest TEXT REFERENCES content_objects(digest), preview TEXT, preview_utf8_bytes INTEGER, PRIMARY KEY (content_id, part_index), CHECK ((kind = 'text' AND text_value IS NOT NULL AND text_utf8_bytes IS NOT NULL AND text_utf8_bytes >= 0 AND text_utf8_bytes = length(CAST(text_value AS BLOB)) AND digest IS NULL AND preview IS NULL AND preview_utf8_bytes IS NULL) OR (kind IN ('media', 'reference') AND text_value IS NULL AND text_utf8_bytes IS NULL AND digest IS NOT NULL AND ((preview IS NULL AND preview_utf8_bytes IS NULL) OR (preview IS NOT NULL AND preview_utf8_bytes IS NOT NULL AND preview_utf8_bytes >= 0 AND preview_utf8_bytes = length(CAST(preview AS BLOB))))))) STRICT"

    [<Literal>]
    let private createAgents =
        "CREATE TABLE agents (singleton INTEGER NOT NULL PRIMARY KEY CHECK (singleton = 1), agent_id TEXT NOT NULL UNIQUE CHECK (length(agent_id) = 70 AND substr(agent_id, 1, 6) = 'agent_' AND substr(agent_id, 7) NOT GLOB '*[^0-9a-f]*'), created_at INTEGER NOT NULL, seed_source TEXT NOT NULL CHECK (length(seed_source) > 0), seed_source_utf8_bytes INTEGER NOT NULL CHECK (seed_source_utf8_bytes >= 0 AND seed_source_utf8_bytes = length(CAST(seed_source AS BLOB))), default_thread_id TEXT NOT NULL UNIQUE, FOREIGN KEY (default_thread_id) REFERENCES threads(thread_id) DEFERRABLE INITIALLY DEFERRED) STRICT"

    [<Literal>]
    let private createDispatcherState =
        "CREATE TABLE dispatcher_state (singleton INTEGER NOT NULL PRIMARY KEY CHECK (singleton = 1), generation INTEGER NOT NULL CHECK (generation >= 0), owner TEXT, owner_utf8_bytes INTEGER, status TEXT NOT NULL CHECK (status IN ('vacant', 'active', 'fenced')), acquired_at INTEGER, fenced_at INTEGER, CHECK ((status = 'vacant' AND generation = 0 AND owner IS NULL AND owner_utf8_bytes IS NULL AND acquired_at IS NULL AND fenced_at IS NULL) OR (status = 'active' AND generation > 0 AND owner IS NOT NULL AND length(CAST(owner AS BLOB)) BETWEEN 1 AND 256 AND owner_utf8_bytes = length(CAST(owner AS BLOB)) AND acquired_at IS NOT NULL AND fenced_at IS NULL) OR (status = 'fenced' AND generation > 0 AND owner IS NOT NULL AND length(CAST(owner AS BLOB)) BETWEEN 1 AND 256 AND owner_utf8_bytes = length(CAST(owner AS BLOB)) AND acquired_at IS NOT NULL AND fenced_at IS NOT NULL))) STRICT"

    [<Literal>]
    let private createSchedulerState =
        "CREATE TABLE scheduler_state (singleton INTEGER NOT NULL PRIMARY KEY CHECK (singleton = 1), turn_number INTEGER NOT NULL CHECK (turn_number >= 0), last_kind TEXT CHECK (last_kind IN ('event', 'action', 'reminder', 'recovery'))) STRICT"

    [<Literal>]
    let private createSchedulerCursors =
        "CREATE TABLE scheduler_cursors (work_kind TEXT NOT NULL PRIMARY KEY CHECK (work_kind IN ('event', 'action', 'reminder', 'recovery')), last_position INTEGER NOT NULL CHECK (last_position >= 0), last_identity TEXT NOT NULL CHECK (length(CAST(last_identity AS BLOB)) <= 256), ceiling_position INTEGER NOT NULL CHECK (ceiling_position >= 0), ceiling_identity TEXT NOT NULL CHECK (length(CAST(ceiling_identity AS BLOB)) <= 256), CHECK ((last_position = 0 AND last_identity = '') OR (last_position > 0 AND length(last_identity) > 0)), CHECK ((ceiling_position = 0 AND ceiling_identity = '') OR (ceiling_position > 0 AND length(ceiling_identity) > 0))) STRICT"

    [<Literal>]
    let private createSchedulerTurns =
        "CREATE TABLE scheduler_turns (turn_number INTEGER NOT NULL PRIMARY KEY CHECK (turn_number > 0), work_kind TEXT NOT NULL CHECK (work_kind IN ('event', 'action', 'reminder', 'recovery')), work_identity TEXT NOT NULL CHECK (length(CAST(work_identity AS BLOB)) BETWEEN 1 AND 256), work_position INTEGER NOT NULL CHECK (work_position > 0), work_version INTEGER NOT NULL CHECK (work_version >= 0), due_at INTEGER, selected_at INTEGER NOT NULL, status TEXT NOT NULL CHECK (status IN ('selected', 'advanced', 'blocked')), completed_at INTEGER, blocker TEXT, blocker_utf8_bytes INTEGER, retry_at INTEGER, CHECK ((status = 'selected' AND completed_at IS NULL AND blocker IS NULL AND blocker_utf8_bytes IS NULL AND retry_at IS NULL) OR (status = 'advanced' AND completed_at IS NOT NULL AND blocker IS NULL AND blocker_utf8_bytes IS NULL AND retry_at IS NULL) OR (status = 'blocked' AND completed_at IS NOT NULL AND blocker IS NOT NULL AND length(blocker) > 0 AND blocker_utf8_bytes IS NOT NULL AND blocker_utf8_bytes > 0 AND blocker_utf8_bytes = length(CAST(blocker AS BLOB)) AND (retry_at IS NULL OR retry_at > completed_at)))) STRICT"

    [<Literal>]
    let private createAuthorityRestrictions =
        "CREATE TABLE authority_restrictions (authority_binding TEXT NOT NULL PRIMARY KEY CHECK (length(CAST(authority_binding AS BLOB)) BETWEEN 1 AND 256), revision INTEGER NOT NULL CHECK (revision > 0), decision TEXT NOT NULL CHECK (decision IN ('allowed', 'revoked')), policy_digest TEXT NOT NULL CHECK (length(policy_digest) = 64 AND policy_digest NOT GLOB '*[^0-9a-f]*'), changed_at INTEGER NOT NULL) STRICT"

    [<Literal>]
    let private createThreads =
        "CREATE TABLE threads (thread_id TEXT NOT NULL PRIMARY KEY CHECK (length(thread_id) = 71 AND substr(thread_id, 1, 7) = 'thread_' AND substr(thread_id, 8) NOT GLOB '*[^0-9a-f]*'), agent_id TEXT NOT NULL REFERENCES agents(agent_id), revision INTEGER NOT NULL CHECK (revision >= 0), event_position INTEGER NOT NULL CHECK (event_position >= 0), history_count INTEGER NOT NULL CHECK (history_count >= 0), working_directory TEXT NOT NULL CHECK (length(working_directory) > 0), working_directory_utf8_bytes INTEGER NOT NULL CHECK (working_directory_utf8_bytes >= 0 AND working_directory_utf8_bytes = length(CAST(working_directory AS BLOB)))) STRICT"

    [<Literal>]
    let private createProfile =
        "CREATE TABLE profile (singleton INTEGER NOT NULL PRIMARY KEY CHECK (singleton = 1), agent_id TEXT NOT NULL UNIQUE REFERENCES agents(agent_id), revision INTEGER NOT NULL CHECK (revision >= 0), content_id TEXT NOT NULL REFERENCES content_values(content_id)) STRICT"

    [<Literal>]
    let private createHistory =
        "CREATE TABLE history (history_position INTEGER NOT NULL PRIMARY KEY CHECK (history_position > 0), history_id TEXT NOT NULL UNIQUE CHECK (length(history_id) = 72 AND substr(history_id, 1, 8) = 'history_' AND substr(history_id, 9) NOT GLOB '*[^0-9a-f]*'), thread_id TEXT NOT NULL REFERENCES threads(thread_id), revision INTEGER NOT NULL CHECK (revision >= 0), recorded_at INTEGER NOT NULL, source_kind TEXT NOT NULL CHECK (source_kind IN ('event', 'agent', 'action')), source_identity TEXT, source_adapter TEXT, source_channel TEXT, source_principal TEXT, source_assurance TEXT, kind TEXT NOT NULL CHECK (kind IN ('event', 'reply', 'state_change', 'action_intent', 'action_result', 'failure')), event_kind TEXT CHECK (event_kind IN ('input', 'startup', 'reminder', 'operation_change', 'continuation')), detail_kind TEXT NOT NULL CHECK (detail_kind IN ('empty', 'available', 'unavailable')), content_id TEXT REFERENCES content_values(content_id), unavailable_reason TEXT, unavailable_reason_utf8_bytes INTEGER, CHECK ((source_kind = 'event' AND source_identity IS NULL AND source_adapter IS NOT NULL AND length(CAST(source_adapter AS BLOB)) BETWEEN 1 AND 256 AND source_channel IS NOT NULL AND length(CAST(source_channel AS BLOB)) BETWEEN 1 AND 256 AND ((source_principal IS NULL AND source_assurance IS NULL) OR (source_principal IS NOT NULL AND length(CAST(source_principal AS BLOB)) BETWEEN 1 AND 256 AND source_assurance IS NOT NULL AND length(CAST(source_assurance AS BLOB)) BETWEEN 1 AND 256))) OR (source_kind = 'agent' AND source_identity IS NOT NULL AND length(source_identity) = 70 AND substr(source_identity, 1, 6) = 'agent_' AND substr(source_identity, 7) NOT GLOB '*[^0-9a-f]*' AND source_adapter IS NULL AND source_channel IS NULL AND source_principal IS NULL AND source_assurance IS NULL) OR (source_kind = 'action' AND source_identity IS NOT NULL AND length(source_identity) = 71 AND substr(source_identity, 1, 7) = 'action_' AND substr(source_identity, 8) NOT GLOB '*[^0-9a-f]*' AND source_adapter IS NULL AND source_channel IS NULL AND source_principal IS NULL AND source_assurance IS NULL)), CHECK ((kind = 'event' AND event_kind IS NOT NULL) OR (kind <> 'event' AND event_kind IS NULL)), CHECK ((detail_kind = 'empty' AND content_id IS NULL AND unavailable_reason IS NULL AND unavailable_reason_utf8_bytes IS NULL) OR (detail_kind = 'available' AND content_id IS NOT NULL AND unavailable_reason IS NULL AND unavailable_reason_utf8_bytes IS NULL) OR (detail_kind = 'unavailable' AND content_id IS NULL AND unavailable_reason IS NOT NULL AND length(unavailable_reason) > 0 AND unavailable_reason_utf8_bytes IS NOT NULL AND unavailable_reason_utf8_bytes >= 0 AND unavailable_reason_utf8_bytes = length(CAST(unavailable_reason AS BLOB))))) STRICT"

    [<Literal>]
    let private createEvents =
        "CREATE TABLE events (admission_position INTEGER NOT NULL PRIMARY KEY CHECK (admission_position > 0), event_id TEXT NOT NULL UNIQUE CHECK (length(event_id) = 70 AND substr(event_id, 1, 6) = 'event_' AND substr(event_id, 7) NOT GLOB '*[^0-9a-f]*'), thread_id TEXT NOT NULL REFERENCES threads(thread_id), source_adapter TEXT NOT NULL CHECK (length(CAST(source_adapter AS BLOB)) BETWEEN 1 AND 256), source_channel TEXT NOT NULL CHECK (length(CAST(source_channel AS BLOB)) BETWEEN 1 AND 256), source_principal TEXT, source_assurance TEXT, reply_adapter TEXT NOT NULL CHECK (length(CAST(reply_adapter AS BLOB)) BETWEEN 1 AND 256), reply_channel TEXT NOT NULL CHECK (length(CAST(reply_channel AS BLOB)) BETWEEN 1 AND 256), reply_principal TEXT, reply_assurance TEXT, kind TEXT NOT NULL CHECK (kind IN ('input', 'startup', 'reminder', 'operation_change', 'continuation')), content_id TEXT NOT NULL REFERENCES content_values(content_id), admitted_at INTEGER NOT NULL, capacity_units INTEGER NOT NULL CHECK (capacity_units > 0), status TEXT NOT NULL CHECK (status IN ('pending', 'accepted')), accepted_event_position INTEGER, accepted_history_position INTEGER UNIQUE REFERENCES history(history_position), UNIQUE (thread_id, accepted_event_position), CHECK ((source_principal IS NULL AND source_assurance IS NULL) OR (source_principal IS NOT NULL AND length(CAST(source_principal AS BLOB)) BETWEEN 1 AND 256 AND source_assurance IS NOT NULL AND length(CAST(source_assurance AS BLOB)) BETWEEN 1 AND 256)), CHECK ((reply_principal IS NULL AND reply_assurance IS NULL) OR (reply_principal IS NOT NULL AND length(CAST(reply_principal AS BLOB)) BETWEEN 1 AND 256 AND reply_assurance IS NOT NULL AND length(CAST(reply_assurance AS BLOB)) BETWEEN 1 AND 256)), CHECK ((status = 'pending' AND accepted_event_position IS NULL AND accepted_history_position IS NULL) OR (status = 'accepted' AND accepted_event_position IS NOT NULL AND accepted_event_position > 0 AND accepted_history_position IS NOT NULL))) STRICT"

    [<Literal>]
    let private createAdmissions =
        "CREATE TABLE admissions (source_adapter TEXT NOT NULL CHECK (length(CAST(source_adapter AS BLOB)) BETWEEN 1 AND 256), source_channel TEXT NOT NULL CHECK (length(CAST(source_channel AS BLOB)) BETWEEN 1 AND 256), principal_scope TEXT NOT NULL CHECK (length(CAST(principal_scope AS BLOB)) <= 256), upstream_identity TEXT NOT NULL CHECK (length(CAST(upstream_identity AS BLOB)) BETWEEN 1 AND 256), payload_digest TEXT NOT NULL CHECK (length(payload_digest) = 64 AND payload_digest NOT GLOB '*[^0-9a-f]*'), event_id TEXT NOT NULL UNIQUE REFERENCES events(event_id), PRIMARY KEY (source_adapter, source_channel, principal_scope, upstream_identity)) STRICT"

    [<Literal>]
    let private createResourceUsage =
        "CREATE TABLE resource_usage (singleton INTEGER NOT NULL PRIMARY KEY CHECK (singleton = 1), ordinary_admission_units INTEGER NOT NULL CHECK (ordinary_admission_units >= 0), retained_record_units INTEGER NOT NULL CHECK (retained_record_units >= 0), open_reserve_units INTEGER NOT NULL CHECK (open_reserve_units >= 0), protected_reserve_units INTEGER NOT NULL CHECK (protected_reserve_units >= 0)) STRICT"

    [<Literal>]
    let private createResourceBalances =
        "CREATE TABLE resource_balances (resource_kind TEXT NOT NULL PRIMARY KEY CHECK (resource_kind IN ('disclosure', 'time', 'retry', 'spend')), consumed_units INTEGER NOT NULL CHECK (consumed_units >= 0), ordinary_reserved_units INTEGER NOT NULL CHECK (ordinary_reserved_units >= 0), recovery_reserved_units INTEGER NOT NULL CHECK (recovery_reserved_units >= 0)) STRICT"

    [<Literal>]
    let private createResourceReservations =
        "CREATE TABLE resource_reservations (owner_kind TEXT NOT NULL CHECK (owner_kind IN ('model', 'action')), owner_identity TEXT NOT NULL CHECK (length(CAST(owner_identity AS BLOB)) BETWEEN 1 AND 256), resource_kind TEXT NOT NULL CHECK (resource_kind IN ('disclosure', 'time', 'retry', 'spend')), pool TEXT NOT NULL CHECK (pool IN ('ordinary', 'recovery')), reserved_units INTEGER NOT NULL CHECK (reserved_units >= 0), status TEXT NOT NULL CHECK (status IN ('open', 'settled')), consumed_units INTEGER, opened_at INTEGER NOT NULL, settled_at INTEGER, PRIMARY KEY (owner_kind, owner_identity, resource_kind), CHECK ((status = 'open' AND consumed_units IS NULL AND settled_at IS NULL) OR (status = 'settled' AND consumed_units IS NOT NULL AND consumed_units >= 0 AND settled_at IS NOT NULL))) STRICT"

    [<Literal>]
    let private createGoals =
        "CREATE TABLE goals (goal_id TEXT NOT NULL PRIMARY KEY CHECK (length(goal_id) = 69 AND substr(goal_id, 1, 5) = 'goal_' AND substr(goal_id, 6) NOT GLOB '*[^0-9a-f]*'), revision INTEGER NOT NULL CHECK (revision >= 0), content_id TEXT NOT NULL REFERENCES content_values(content_id), status TEXT NOT NULL CHECK (status IN ('active', 'deferred', 'completed', 'retired')), reason TEXT, reason_utf8_bytes INTEGER, CHECK ((status = 'active' AND reason IS NULL AND reason_utf8_bytes IS NULL) OR (status <> 'active' AND reason IS NOT NULL AND length(reason) > 0 AND reason_utf8_bytes IS NOT NULL AND reason_utf8_bytes >= 0 AND reason_utf8_bytes = length(CAST(reason AS BLOB))))) STRICT"

    [<Literal>]
    let private createGoalEvidence =
        "CREATE TABLE goal_evidence (goal_id TEXT NOT NULL REFERENCES goals(goal_id) ON DELETE CASCADE, evidence_index INTEGER NOT NULL CHECK (evidence_index >= 0), kind TEXT NOT NULL CHECK (kind IN ('event', 'history', 'content')), reference TEXT NOT NULL CHECK (length(reference) > 0), PRIMARY KEY (goal_id, evidence_index), UNIQUE (goal_id, kind, reference)) STRICT"

    [<Literal>]
    let private createMemories =
        "CREATE TABLE memories (memory_position INTEGER PRIMARY KEY AUTOINCREMENT CHECK (memory_position > 0), memory_id TEXT NOT NULL UNIQUE CHECK (length(memory_id) = 71 AND substr(memory_id, 1, 7) = 'memory_' AND substr(memory_id, 8) NOT GLOB '*[^0-9a-f]*'), revision INTEGER NOT NULL CHECK (revision >= 0), content_id TEXT NOT NULL REFERENCES content_values(content_id), pin TEXT NOT NULL CHECK (pin IN ('unpinned', 'pinned')), kind TEXT NOT NULL CHECK (kind IN ('note', 'direct_statement', 'observation', 'inference', 'summary')), confidence TEXT, uncertainty TEXT, uncertainty_utf8_bytes INTEGER, scope TEXT, scope_utf8_bytes INTEGER, known_omissions TEXT, known_omissions_utf8_bytes INTEGER, CHECK ((kind IN ('note', 'direct_statement', 'observation') AND confidence IS NULL AND uncertainty IS NULL AND uncertainty_utf8_bytes IS NULL AND scope IS NULL AND scope_utf8_bytes IS NULL AND known_omissions IS NULL AND known_omissions_utf8_bytes IS NULL) OR (kind = 'inference' AND confidence IS NOT NULL AND uncertainty IS NOT NULL AND length(uncertainty) > 0 AND uncertainty_utf8_bytes IS NOT NULL AND uncertainty_utf8_bytes >= 0 AND uncertainty_utf8_bytes = length(CAST(uncertainty AS BLOB)) AND scope IS NULL AND scope_utf8_bytes IS NULL AND known_omissions IS NULL AND known_omissions_utf8_bytes IS NULL) OR (kind = 'summary' AND confidence IS NULL AND uncertainty IS NULL AND uncertainty_utf8_bytes IS NULL AND scope IS NOT NULL AND length(scope) > 0 AND scope_utf8_bytes IS NOT NULL AND scope_utf8_bytes >= 0 AND scope_utf8_bytes = length(CAST(scope AS BLOB)) AND known_omissions IS NOT NULL AND length(known_omissions) > 0 AND known_omissions_utf8_bytes IS NOT NULL AND known_omissions_utf8_bytes >= 0 AND known_omissions_utf8_bytes = length(CAST(known_omissions AS BLOB))))) STRICT"

    [<Literal>]
    let private createMemoryEvidence =
        "CREATE TABLE memory_evidence (memory_id TEXT NOT NULL REFERENCES memories(memory_id) ON DELETE CASCADE, evidence_index INTEGER NOT NULL CHECK (evidence_index >= 0), kind TEXT NOT NULL CHECK (kind IN ('event', 'history', 'content')), reference TEXT NOT NULL CHECK (length(reference) > 0), PRIMARY KEY (memory_id, evidence_index), UNIQUE (memory_id, kind, reference)) STRICT"

    [<Literal>]
    let private createCurrentInputs =
        "CREATE TABLE current_inputs (target_kind TEXT NOT NULL CHECK (target_kind IN ('capabilities', 'required_open_operation', 'required_capability', 'required_limit')), target_identity TEXT NOT NULL CHECK (length(target_identity) > 0), revision INTEGER NOT NULL CHECK (revision >= 0), value_digest TEXT NOT NULL CHECK (length(value_digest) = 64 AND value_digest NOT GLOB '*[^0-9a-f]*'), PRIMARY KEY (target_kind, target_identity)) STRICT"

    [<Literal>]
    let private createModelCalls =
        "CREATE TABLE model_calls (call_id TEXT NOT NULL PRIMARY KEY CHECK (length(call_id) = 69 AND substr(call_id, 1, 5) = 'call_' AND substr(call_id, 6) NOT GLOB '*[^0-9a-f]*'), event_id TEXT NOT NULL, thread_id TEXT NOT NULL REFERENCES threads(thread_id), attempt_number INTEGER NOT NULL CHECK (attempt_number > 0), context_encoding TEXT NOT NULL CHECK (context_encoding = 'galatea-fsharp-json-v1'), context_digest TEXT NOT NULL CHECK (length(context_digest) = 64 AND context_digest NOT GLOB '*[^0-9a-f]*'), context_byte_length INTEGER NOT NULL CHECK (context_byte_length >= 0), context_payload BLOB NOT NULL CHECK (context_byte_length = length(context_payload)), recorded_at INTEGER NOT NULL, status TEXT NOT NULL CHECK (status IN ('recorded', 'accepted', 'rejected')), closed_at INTEGER, rejection TEXT, total_capacity_units INTEGER NOT NULL CHECK (total_capacity_units >= 0), response_reserve_units INTEGER NOT NULL CHECK (response_reserve_units >= 0), recovery_reserve_units INTEGER NOT NULL CHECK (recovery_reserve_units >= 0), UNIQUE (event_id, attempt_number), FOREIGN KEY (event_id, thread_id) REFERENCES events(event_id, thread_id), CHECK ((status = 'recorded' AND closed_at IS NULL AND rejection IS NULL) OR (status = 'accepted' AND closed_at IS NOT NULL AND rejection IS NULL) OR (status = 'rejected' AND closed_at IS NOT NULL AND rejection IS NOT NULL AND length(rejection) > 0))) STRICT"

    [<Literal>]
    let private createModelAttempts =
        "CREATE TABLE model_attempts (call_id TEXT NOT NULL PRIMARY KEY REFERENCES model_calls(call_id) ON DELETE CASCADE, provider TEXT NOT NULL CHECK (length(CAST(provider AS BLOB)) BETWEEN 1 AND 256), account TEXT NOT NULL CHECK (length(CAST(account AS BLOB)) BETWEEN 1 AND 256), model TEXT NOT NULL CHECK (length(CAST(model AS BLOB)) BETWEEN 1 AND 256), transport TEXT NOT NULL CHECK (length(CAST(transport AS BLOB)) BETWEEN 1 AND 256), credential_binding TEXT NOT NULL CHECK (length(CAST(credential_binding AS BLOB)) BETWEEN 1 AND 256), dispatcher_owner TEXT NOT NULL CHECK (length(CAST(dispatcher_owner AS BLOB)) BETWEEN 1 AND 256), dispatcher_generation INTEGER NOT NULL CHECK (dispatcher_generation > 0), restriction_revision INTEGER NOT NULL CHECK (restriction_revision > 0), restriction_digest TEXT NOT NULL CHECK (length(restriction_digest) = 64 AND restriction_digest NOT GLOB '*[^0-9a-f]*'), authorized_at INTEGER NOT NULL, status TEXT NOT NULL CHECK (status IN ('authorized', 'returned', 'failed', 'lost')), completed_at INTEGER, response_digest TEXT, response_byte_length INTEGER, response_payload BLOB, diagnostic TEXT, diagnostic_utf8_bytes INTEGER, CHECK ((status = 'authorized' AND completed_at IS NULL AND response_digest IS NULL AND response_byte_length IS NULL AND response_payload IS NULL AND diagnostic IS NULL AND diagnostic_utf8_bytes IS NULL) OR (status = 'returned' AND completed_at IS NOT NULL AND response_digest IS NOT NULL AND length(response_digest) = 64 AND response_digest NOT GLOB '*[^0-9a-f]*' AND response_byte_length IS NOT NULL AND response_byte_length >= 0 AND response_payload IS NOT NULL AND response_byte_length = length(response_payload) AND diagnostic IS NULL AND diagnostic_utf8_bytes IS NULL) OR (status IN ('failed', 'lost') AND completed_at IS NOT NULL AND response_digest IS NULL AND response_byte_length IS NULL AND response_payload IS NULL AND diagnostic IS NOT NULL AND length(diagnostic) > 0 AND diagnostic_utf8_bytes IS NOT NULL AND diagnostic_utf8_bytes > 0 AND diagnostic_utf8_bytes = length(CAST(diagnostic AS BLOB))))) STRICT"

    [<Literal>]
    let private createModelContextReads =
        "CREATE TABLE model_context_reads (call_id TEXT NOT NULL REFERENCES model_calls(call_id) ON DELETE CASCADE, target_kind TEXT NOT NULL CHECK (target_kind IN ('profile', 'goal', 'memory', 'history', 'thread', 'capabilities', 'required_open_operation', 'required_capability', 'required_limit')), target_identity TEXT NOT NULL, recorded_revision INTEGER NOT NULL CHECK (recorded_revision >= 0), PRIMARY KEY (call_id, target_kind, target_identity), CHECK ((target_kind = 'profile' AND target_identity = '') OR (target_kind <> 'profile' AND length(target_identity) > 0))) STRICT"

    [<Literal>]
    let private createTransitions =
        "CREATE TABLE transitions (event_id TEXT NOT NULL PRIMARY KEY REFERENCES events(event_id), call_id TEXT NOT NULL UNIQUE REFERENCES model_calls(call_id), committed_at INTEGER NOT NULL, proposal_encoding TEXT NOT NULL CHECK (proposal_encoding = 'galatea-fsharp-json-v1'), proposal_digest TEXT NOT NULL CHECK (length(proposal_digest) = 64 AND proposal_digest NOT GLOB '*[^0-9a-f]*'), proposal_byte_length INTEGER NOT NULL CHECK (proposal_byte_length >= 0), proposal_payload BLOB NOT NULL CHECK (proposal_byte_length = length(proposal_payload)), first_history_position INTEGER NOT NULL REFERENCES history(history_position), last_history_position INTEGER NOT NULL REFERENCES history(history_position), transition_units INTEGER NOT NULL CHECK (transition_units > 0), CHECK (last_history_position >= first_history_position)) STRICT"

    [<Literal>]
    let private createStateChanges =
        "CREATE TABLE state_changes (event_id TEXT NOT NULL REFERENCES transitions(event_id) ON DELETE CASCADE, change_order INTEGER NOT NULL CHECK (change_order >= 0), name TEXT NOT NULL CHECK (length(CAST(name AS BLOB)) BETWEEN 1 AND 64), kind TEXT NOT NULL CHECK (kind IN ('profile_replaced', 'goal_created', 'goal_revised', 'goal_status_changed', 'memory_created', 'memory_revised', 'memory_pin_changed', 'memory_retired', 'history_detail_retired')), target_identity TEXT, resulting_revision INTEGER CHECK (resulting_revision >= 0), content_id TEXT REFERENCES content_values(content_id), history_position INTEGER NOT NULL UNIQUE REFERENCES history(history_position), PRIMARY KEY (event_id, change_order)) STRICT"

    [<Literal>]
    let private createActions =
        "CREATE TABLE actions (action_id TEXT NOT NULL PRIMARY KEY CHECK (length(action_id) = 71 AND substr(action_id, 1, 7) = 'action_' AND substr(action_id, 8) NOT GLOB '*[^0-9a-f]*'), event_id TEXT NOT NULL REFERENCES transitions(event_id), thread_id TEXT NOT NULL REFERENCES threads(thread_id), working_directory TEXT NOT NULL CHECK (length(working_directory) > 0), working_directory_utf8_bytes INTEGER NOT NULL CHECK (working_directory_utf8_bytes >= 0 AND working_directory_utf8_bytes = length(CAST(working_directory AS BLOB))), action_order INTEGER NOT NULL CHECK (action_order >= 0), intent_kind TEXT NOT NULL CHECK (intent_kind IN ('reply', 'internal_continuation', 'tool_call')), content_id TEXT NOT NULL REFERENCES content_values(content_id), tool_name TEXT, tool_digest TEXT, destination_adapter TEXT, destination_channel TEXT, destination_principal TEXT, destination_assurance TEXT, status TEXT NOT NULL CHECK (status IN ('recorded', 'authorized', 'open', 'settled', 'delivered')), open_reserve_units INTEGER NOT NULL CHECK (open_reserve_units >= 0), recovery_reserve_units INTEGER NOT NULL CHECK (recovery_reserve_units >= 0 AND recovery_reserve_units <= open_reserve_units), history_position INTEGER NOT NULL UNIQUE REFERENCES history(history_position), UNIQUE (event_id, action_order), CHECK ((intent_kind = 'reply' AND tool_name IS NULL AND tool_digest IS NULL AND destination_adapter IS NOT NULL AND length(CAST(destination_adapter AS BLOB)) BETWEEN 1 AND 256 AND destination_channel IS NOT NULL AND length(CAST(destination_channel AS BLOB)) BETWEEN 1 AND 256 AND ((destination_principal IS NULL AND destination_assurance IS NULL) OR (destination_principal IS NOT NULL AND length(CAST(destination_principal AS BLOB)) BETWEEN 1 AND 256 AND destination_assurance IS NOT NULL AND length(CAST(destination_assurance AS BLOB)) BETWEEN 1 AND 256))) OR (intent_kind = 'internal_continuation' AND tool_name IS NULL AND tool_digest IS NULL AND destination_adapter IS NULL AND destination_channel IS NULL AND destination_principal IS NULL AND destination_assurance IS NULL) OR (intent_kind = 'tool_call' AND tool_name IS NOT NULL AND length(tool_name) > 0 AND tool_digest IS NOT NULL AND length(tool_digest) = 64 AND tool_digest NOT GLOB '*[^0-9a-f]*' AND destination_adapter IS NULL AND destination_channel IS NULL AND destination_principal IS NULL AND destination_assurance IS NULL)), CHECK (status IN ('authorized', 'open') OR (open_reserve_units = 0 AND recovery_reserve_units = 0)), CHECK (status <> 'delivered' OR intent_kind = 'reply')) STRICT"

    [<Literal>]
    let private createActionAttempts =
        "CREATE TABLE action_attempts (action_id TEXT NOT NULL REFERENCES actions(action_id) ON DELETE CASCADE, attempt_number INTEGER NOT NULL CHECK (attempt_number > 0), attempt_kind TEXT NOT NULL CHECK (attempt_kind IN ('initial', 'recovery')), target_attempt_number INTEGER, request_content_id TEXT NOT NULL REFERENCES content_values(content_id), adapter TEXT NOT NULL CHECK (length(CAST(adapter AS BLOB)) BETWEEN 1 AND 256), implementation_digest TEXT NOT NULL CHECK (length(implementation_digest) = 64 AND implementation_digest NOT GLOB '*[^0-9a-f]*'), authority_binding TEXT NOT NULL CHECK (length(CAST(authority_binding AS BLOB)) BETWEEN 1 AND 256), credential_binding TEXT NOT NULL CHECK (length(CAST(credential_binding AS BLOB)) BETWEEN 1 AND 256), dispatcher_generation INTEGER NOT NULL CHECK (dispatcher_generation > 0), dispatcher_owner TEXT NOT NULL CHECK (length(CAST(dispatcher_owner AS BLOB)) BETWEEN 1 AND 256), restriction_revision INTEGER NOT NULL CHECK (restriction_revision > 0), restriction_digest TEXT NOT NULL CHECK (length(restriction_digest) = 64 AND restriction_digest NOT GLOB '*[^0-9a-f]*'), effect_kind TEXT NOT NULL CHECK (effect_kind IN ('read_only', 'mutating')), repeatability_kind TEXT NOT NULL CHECK (repeatability_kind IN ('unsafe', 'deduplicated', 'proven_safe')), repeatability_evidence TEXT, repeatability_evidence_utf8_bytes INTEGER, conflict_kind TEXT NOT NULL CHECK (conflict_kind IN ('broad', 'known')), recovery_kind TEXT NOT NULL CHECK (recovery_kind IN ('reconcile_only', 'reconcile_or_repeat')), maximum_result_bytes INTEGER NOT NULL CHECK (maximum_result_bytes >= 0), maximum_running_handle_bytes INTEGER NOT NULL CHECK (maximum_running_handle_bytes >= 0), maximum_notifications INTEGER NOT NULL CHECK (maximum_notifications >= 0), maximum_recovery_attempts INTEGER NOT NULL CHECK (maximum_recovery_attempts >= 0), disclosure_limit_units INTEGER NOT NULL CHECK (disclosure_limit_units >= 0), disclosure_protected_units INTEGER NOT NULL CHECK (disclosure_protected_units >= 0 AND disclosure_protected_units <= disclosure_limit_units), time_limit_units INTEGER NOT NULL CHECK (time_limit_units >= 0), time_protected_units INTEGER NOT NULL CHECK (time_protected_units >= 0 AND time_protected_units <= time_limit_units), retry_limit_units INTEGER NOT NULL CHECK (retry_limit_units >= 0), retry_protected_units INTEGER NOT NULL CHECK (retry_protected_units >= 0 AND retry_protected_units <= retry_limit_units), spend_limit_units INTEGER NOT NULL CHECK (spend_limit_units >= 0), spend_protected_units INTEGER NOT NULL CHECK (spend_protected_units >= 0 AND spend_protected_units <= spend_limit_units), maximum_attempt_milliseconds INTEGER NOT NULL CHECK (maximum_attempt_milliseconds > 0 AND maximum_attempt_milliseconds <= 4294967295 AND maximum_attempt_milliseconds <= time_limit_units), maximum_attempt_spend INTEGER NOT NULL CHECK (maximum_attempt_spend >= 0 AND maximum_attempt_spend <= spend_limit_units), notification_rule_content_id TEXT REFERENCES content_values(content_id), authorized_at INTEGER NOT NULL, total_reserved_units INTEGER NOT NULL CHECK (total_reserved_units >= 0), result_reserved_units INTEGER NOT NULL CHECK (result_reserved_units >= 0), recovery_reserved_units INTEGER NOT NULL CHECK (recovery_reserved_units >= 0), PRIMARY KEY (action_id, attempt_number), FOREIGN KEY (action_id, target_attempt_number) REFERENCES action_attempts(action_id, attempt_number), CHECK ((attempt_kind = 'initial' AND attempt_number = 1 AND target_attempt_number IS NULL) OR (attempt_kind = 'recovery' AND attempt_number > 1 AND target_attempt_number IS NOT NULL AND target_attempt_number < attempt_number)), CHECK ((repeatability_kind = 'unsafe' AND repeatability_evidence IS NULL AND repeatability_evidence_utf8_bytes IS NULL) OR (repeatability_kind IN ('deduplicated', 'proven_safe') AND repeatability_evidence IS NOT NULL AND length(repeatability_evidence) > 0 AND repeatability_evidence_utf8_bytes IS NOT NULL AND repeatability_evidence_utf8_bytes = length(CAST(repeatability_evidence AS BLOB)))), CHECK (recovery_kind = 'reconcile_only' OR repeatability_kind IN ('deduplicated', 'proven_safe')), CHECK (result_reserved_units <= total_reserved_units AND recovery_reserved_units <= total_reserved_units - result_reserved_units)) STRICT"

    [<Literal>]
    let private createActionAttemptConflicts =
        "CREATE TABLE action_attempt_conflicts (action_id TEXT NOT NULL, attempt_number INTEGER NOT NULL, conflict_key TEXT NOT NULL CHECK (length(CAST(conflict_key AS BLOB)) BETWEEN 1 AND 512), PRIMARY KEY (action_id, attempt_number, conflict_key), FOREIGN KEY (action_id, attempt_number) REFERENCES action_attempts(action_id, attempt_number) ON DELETE CASCADE) STRICT"

    [<Literal>]
    let private createActionChanges =
        "CREATE TABLE action_changes (action_id TEXT NOT NULL REFERENCES actions(action_id) ON DELETE CASCADE, change_number INTEGER NOT NULL CHECK (change_number > 0), attempt_number INTEGER NOT NULL, change_identity TEXT NOT NULL CHECK (length(CAST(change_identity AS BLOB)) BETWEEN 1 AND 256), kind TEXT NOT NULL CHECK (kind IN ('invocation', 'settlement', 'notification', 'recovery_exhausted')), invocation_outcome TEXT CHECK (invocation_outcome IN ('returned', 'refused', 'uncertain')), effect_settlement TEXT CHECK (effect_settlement IN ('proven_stopped', 'may_still_run')), content_id TEXT NOT NULL REFERENCES content_values(content_id), running_handle_content_id TEXT REFERENCES content_values(content_id), capacity_units INTEGER NOT NULL CHECK (capacity_units > 0), recorded_at INTEGER NOT NULL, event_id TEXT NOT NULL UNIQUE REFERENCES events(event_id), history_position INTEGER NOT NULL UNIQUE REFERENCES history(history_position), PRIMARY KEY (action_id, change_number), UNIQUE (action_id, change_identity), FOREIGN KEY (action_id, attempt_number) REFERENCES action_attempts(action_id, attempt_number), CHECK ((kind = 'invocation' AND ((invocation_outcome = 'returned' AND effect_settlement IN ('proven_stopped', 'may_still_run')) OR (invocation_outcome = 'refused' AND effect_settlement = 'proven_stopped') OR (invocation_outcome = 'uncertain' AND effect_settlement = 'may_still_run')) AND (running_handle_content_id IS NULL OR (invocation_outcome = 'returned' AND effect_settlement = 'may_still_run'))) OR (kind = 'settlement' AND invocation_outcome IS NULL AND effect_settlement = 'proven_stopped' AND running_handle_content_id IS NULL) OR (kind IN ('notification', 'recovery_exhausted') AND invocation_outcome IS NULL AND effect_settlement IS NULL AND running_handle_content_id IS NULL))) STRICT"

    [<Literal>]
    let private createReplyDeliveryAttempts =
        "CREATE TABLE reply_delivery_attempts (action_id TEXT NOT NULL PRIMARY KEY REFERENCES actions(action_id) ON DELETE CASCADE, dispatcher_generation INTEGER NOT NULL CHECK (dispatcher_generation > 0), dispatcher_owner TEXT NOT NULL CHECK (length(CAST(dispatcher_owner AS BLOB)) BETWEEN 1 AND 256), authorized_at INTEGER NOT NULL, status TEXT NOT NULL CHECK (status IN ('authorized', 'delivered', 'uncertain')), completed_at INTEGER, diagnostic TEXT, diagnostic_utf8_bytes INTEGER, CHECK ((status = 'authorized' AND completed_at IS NULL AND diagnostic IS NULL AND diagnostic_utf8_bytes IS NULL) OR (status = 'delivered' AND completed_at IS NOT NULL AND diagnostic IS NULL AND diagnostic_utf8_bytes IS NULL) OR (status = 'uncertain' AND completed_at IS NOT NULL AND diagnostic IS NOT NULL AND length(diagnostic) > 0 AND diagnostic_utf8_bytes IS NOT NULL AND diagnostic_utf8_bytes > 0 AND diagnostic_utf8_bytes = length(CAST(diagnostic AS BLOB))))) STRICT"

    [<Literal>]
    let private createSubagents =
        "CREATE TABLE subagents (subagent_id TEXT NOT NULL PRIMARY KEY CHECK (length(subagent_id) = 73 AND substr(subagent_id, 1, 9) = 'subagent_' AND substr(subagent_id, 10) NOT GLOB '*[^0-9a-f]*'), start_action_id TEXT NOT NULL UNIQUE REFERENCES actions(action_id), caller_thread_id TEXT NOT NULL REFERENCES threads(thread_id), child_thread_id TEXT NOT NULL UNIQUE REFERENCES threads(thread_id), initial_event_id TEXT NOT NULL UNIQUE REFERENCES events(event_id), initial_content_id TEXT NOT NULL REFERENCES content_values(content_id), provider TEXT NOT NULL CHECK (length(CAST(provider AS BLOB)) BETWEEN 1 AND 256), account TEXT NOT NULL CHECK (length(CAST(account AS BLOB)) BETWEEN 1 AND 256), model TEXT NOT NULL CHECK (length(CAST(model AS BLOB)) BETWEEN 1 AND 256), transport TEXT NOT NULL CHECK (length(CAST(transport AS BLOB)) BETWEEN 1 AND 256), credential_binding TEXT NOT NULL CHECK (length(CAST(credential_binding AS BLOB)) BETWEEN 1 AND 256), environment_binding TEXT NOT NULL CHECK (length(CAST(environment_binding AS BLOB)) BETWEEN 1 AND 256), depth INTEGER NOT NULL CHECK (depth > 0), maximum_turns INTEGER NOT NULL CHECK (maximum_turns > 0), maximum_actions_per_turn INTEGER NOT NULL CHECK (maximum_actions_per_turn >= 0), maximum_duration_ms INTEGER NOT NULL CHECK (maximum_duration_ms > 0), status TEXT NOT NULL CHECK (status IN ('running', 'cancel_requested', 'completed', 'failed', 'lost', 'cancelled')), created_at INTEGER NOT NULL, cancel_requested_at INTEGER, terminal_kind TEXT CHECK (terminal_kind IN ('completed', 'failed', 'lost', 'cancelled')), terminal_content_id TEXT REFERENCES content_values(content_id), terminal_at INTEGER, CHECK ((status = 'running' AND cancel_requested_at IS NULL AND terminal_kind IS NULL AND terminal_content_id IS NULL AND terminal_at IS NULL) OR (status = 'cancel_requested' AND cancel_requested_at IS NOT NULL AND terminal_kind IS NULL AND terminal_content_id IS NULL AND terminal_at IS NULL) OR (status IN ('completed', 'failed', 'lost') AND cancel_requested_at IS NULL AND terminal_kind = status AND terminal_content_id IS NOT NULL AND terminal_at IS NOT NULL) OR (status = 'cancelled' AND cancel_requested_at IS NOT NULL AND cancel_requested_at <= terminal_at AND terminal_kind = 'cancelled' AND terminal_content_id IS NOT NULL AND terminal_at IS NOT NULL))) STRICT"

    [<Literal>]
    let private createSubagentTools =
        "CREATE TABLE subagent_tools (subagent_id TEXT NOT NULL REFERENCES subagents(subagent_id) ON DELETE CASCADE, tool_order INTEGER NOT NULL CHECK (tool_order >= 0), tool_name TEXT NOT NULL CHECK (length(CAST(tool_name AS BLOB)) BETWEEN 1 AND 256), tool_digest TEXT NOT NULL CHECK (length(tool_digest) = 64 AND tool_digest NOT GLOB '*[^0-9a-f]*'), PRIMARY KEY (subagent_id, tool_order), UNIQUE (subagent_id, tool_name)) STRICT"

    [<Literal>]
    let private createSubagentCommands =
        "CREATE TABLE subagent_commands (action_id TEXT NOT NULL PRIMARY KEY REFERENCES actions(action_id), subagent_id TEXT NOT NULL REFERENCES subagents(subagent_id), command_kind TEXT NOT NULL CHECK (command_kind IN ('steer', 'cancel')), outcome TEXT NOT NULL CHECK (outcome IN ('accepted', 'inactive')), content_id TEXT REFERENCES content_values(content_id), event_id TEXT UNIQUE REFERENCES events(event_id), recorded_at INTEGER NOT NULL, CHECK ((command_kind = 'steer' AND content_id IS NOT NULL AND ((outcome = 'accepted' AND event_id IS NOT NULL) OR (outcome = 'inactive' AND event_id IS NULL))) OR (command_kind = 'cancel' AND content_id IS NULL AND event_id IS NULL))) STRICT"

    [<Literal>]
    let private createReminders =
        "CREATE TABLE reminders (reminder_id TEXT NOT NULL PRIMARY KEY CHECK (length(reminder_id) = 73 AND substr(reminder_id, 1, 9) = 'reminder_' AND substr(reminder_id, 10) NOT GLOB '*[^0-9a-f]*'), reminder_position INTEGER NOT NULL UNIQUE CHECK (reminder_position > 0), thread_id TEXT NOT NULL REFERENCES threads(thread_id), creating_action_id TEXT NOT NULL UNIQUE REFERENCES actions(action_id), revision INTEGER NOT NULL CHECK (revision >= 0), content_id TEXT NOT NULL REFERENCES content_values(content_id), schedule_kind TEXT NOT NULL CHECK (schedule_kind IN ('one_time', 'elapsed', 'calendar')), one_time_at INTEGER, elapsed_first_at INTEGER, elapsed_interval_ms INTEGER, calendar_anchor_ticks INTEGER, calendar_time_zone TEXT, calendar_time_zone_utf8_bytes INTEGER, calendar_months INTEGER, calendar_days INTEGER, calendar_skipped TEXT, calendar_repeated TEXT, status TEXT NOT NULL CHECK (status IN ('active', 'completed', 'cancelled')), next_sequence INTEGER, next_scheduled_at INTEGER, backlog_first_sequence INTEGER, backlog_last_sequence INTEGER, backlog_count INTEGER, backlog_first_at INTEGER, backlog_last_at INTEGER, created_at INTEGER NOT NULL, cancelled_at INTEGER, cancelled_by_action_id TEXT REFERENCES actions(action_id), CHECK ((schedule_kind = 'one_time' AND one_time_at IS NOT NULL AND elapsed_first_at IS NULL AND elapsed_interval_ms IS NULL AND calendar_anchor_ticks IS NULL AND calendar_time_zone IS NULL AND calendar_time_zone_utf8_bytes IS NULL AND calendar_months IS NULL AND calendar_days IS NULL AND calendar_skipped IS NULL AND calendar_repeated IS NULL) OR (schedule_kind = 'elapsed' AND one_time_at IS NULL AND elapsed_first_at IS NOT NULL AND elapsed_interval_ms IS NOT NULL AND elapsed_interval_ms > 0 AND calendar_anchor_ticks IS NULL AND calendar_time_zone IS NULL AND calendar_time_zone_utf8_bytes IS NULL AND calendar_months IS NULL AND calendar_days IS NULL AND calendar_skipped IS NULL AND calendar_repeated IS NULL) OR (schedule_kind = 'calendar' AND one_time_at IS NULL AND elapsed_first_at IS NULL AND elapsed_interval_ms IS NULL AND calendar_anchor_ticks IS NOT NULL AND calendar_anchor_ticks BETWEEN 0 AND 3155378975999999999 AND calendar_anchor_ticks % 10000 = 0 AND calendar_time_zone IS NOT NULL AND length(CAST(calendar_time_zone AS BLOB)) BETWEEN 1 AND 256 AND calendar_time_zone_utf8_bytes IS NOT NULL AND calendar_time_zone_utf8_bytes = length(CAST(calendar_time_zone AS BLOB)) AND calendar_months IS NOT NULL AND calendar_months >= 0 AND calendar_days IS NOT NULL AND calendar_days >= 0 AND (calendar_months > 0 OR calendar_days > 0) AND calendar_skipped IS NOT NULL AND calendar_skipped IN ('offset_before', 'offset_after') AND calendar_repeated IS NOT NULL AND calendar_repeated IN ('earlier', 'later'))), CHECK ((status = 'active' AND next_sequence IS NOT NULL AND next_sequence > 0 AND next_scheduled_at IS NOT NULL AND cancelled_at IS NULL AND cancelled_by_action_id IS NULL) OR (status = 'completed' AND next_sequence IS NULL AND next_scheduled_at IS NULL AND cancelled_at IS NULL AND cancelled_by_action_id IS NULL) OR (status = 'cancelled' AND next_sequence IS NULL AND next_scheduled_at IS NULL AND cancelled_at IS NOT NULL AND cancelled_by_action_id IS NOT NULL)), CHECK ((backlog_first_sequence IS NULL AND backlog_last_sequence IS NULL AND backlog_count IS NULL AND backlog_first_at IS NULL AND backlog_last_at IS NULL) OR (backlog_first_sequence IS NOT NULL AND backlog_first_sequence > 0 AND backlog_last_sequence IS NOT NULL AND backlog_last_sequence >= backlog_first_sequence AND backlog_count IS NOT NULL AND backlog_count = backlog_last_sequence - backlog_first_sequence + 1 AND backlog_first_at IS NOT NULL AND backlog_last_at IS NOT NULL))) STRICT"

    [<Literal>]
    let private createReminderCommands =
        "CREATE TABLE reminder_commands (action_id TEXT NOT NULL PRIMARY KEY REFERENCES actions(action_id), command_kind TEXT NOT NULL CHECK (command_kind IN ('create', 'cancel')), reminder_id TEXT NOT NULL REFERENCES reminders(reminder_id), outcome TEXT NOT NULL CHECK (outcome IN ('created', 'cancelled', 'already_inactive')), recorded_at INTEGER NOT NULL, CHECK ((command_kind = 'create' AND outcome = 'created') OR (command_kind = 'cancel' AND outcome IN ('cancelled', 'already_inactive')))) STRICT"

    [<Literal>]
    let private createReminderOccurrences =
        "CREATE TABLE reminder_occurrences (reminder_id TEXT NOT NULL REFERENCES reminders(reminder_id), first_sequence INTEGER NOT NULL CHECK (first_sequence > 0), occurrence_id TEXT NOT NULL UNIQUE CHECK (length(occurrence_id) = 75 AND substr(occurrence_id, 1, 11) = 'occurrence_' AND substr(occurrence_id, 12) NOT GLOB '*[^0-9a-f]*'), last_sequence INTEGER NOT NULL CHECK (last_sequence >= first_sequence), occurrence_count INTEGER NOT NULL CHECK (occurrence_count = last_sequence - first_sequence + 1), first_scheduled_at INTEGER NOT NULL, last_scheduled_at INTEGER NOT NULL, delivered_at INTEGER NOT NULL, scheduler_turn_number INTEGER NOT NULL UNIQUE REFERENCES scheduler_turns(turn_number), event_id TEXT NOT NULL UNIQUE REFERENCES events(event_id), status TEXT NOT NULL CHECK (status IN ('pending', 'accepted')), PRIMARY KEY (reminder_id, first_sequence)) STRICT"

    [<Literal>]
    let private createRecordedModelCallIndex =
        "CREATE UNIQUE INDEX model_calls_one_recorded_per_event ON model_calls(event_id) WHERE status = 'recorded'"

    [<Literal>]
    let private createEventThreadIdentityIndex =
        "CREATE UNIQUE INDEX events_identity_thread ON events(event_id, thread_id)"

    [<Literal>]
    let private createRecordedThreadModelCallIndex =
        "CREATE UNIQUE INDEX model_calls_one_recorded_per_thread ON model_calls(thread_id) WHERE status = 'recorded'"

    [<Literal>]
    let private createRecordedActionsIndex =
        "CREATE INDEX actions_recorded_position ON actions(history_position) WHERE status = 'recorded'"

    [<Literal>]
    let private createOpenActionsIndex =
        "CREATE INDEX actions_open_position ON actions(history_position) WHERE status IN ('authorized', 'open')"

    [<Literal>]
    let private createThreadUnfinishedActionsIndex =
        "CREATE INDEX actions_unfinished_by_thread ON actions(thread_id, history_position) WHERE status IN ('recorded', 'authorized', 'open')"

    [<Literal>]
    let private createInitialActionAttemptIndex =
        "CREATE UNIQUE INDEX action_attempts_one_initial ON action_attempts(action_id) WHERE attempt_kind = 'initial'"

    [<Literal>]
    let private createInvocationActionChangeIndex =
        "CREATE UNIQUE INDEX action_changes_one_invocation ON action_changes(action_id) WHERE kind = 'invocation'"

    [<Literal>]
    let private createSettlementActionChangeIndex =
        "CREATE UNIQUE INDEX action_changes_one_settlement ON action_changes(action_id) WHERE kind = 'settlement'"

    [<Literal>]
    let private createRecoveryExhaustionActionChangeIndex =
        "CREATE UNIQUE INDEX action_changes_one_recovery_exhausted ON action_changes(action_id) WHERE kind = 'recovery_exhausted'"

    [<Literal>]
    let private createOpenSchedulerTurnIndex =
        "CREATE UNIQUE INDEX scheduler_turns_one_selected ON scheduler_turns(status) WHERE status = 'selected'"

    [<Literal>]
    let private createSchedulerCandidateTurnsIndex =
        "CREATE INDEX scheduler_turns_candidate ON scheduler_turns(work_kind, work_identity, turn_number DESC)"

    [<Literal>]
    let private createPendingReminderOccurrenceIndex =
        "CREATE UNIQUE INDEX reminder_occurrences_one_pending ON reminder_occurrences(reminder_id) WHERE status = 'pending'"

    [<Literal>]
    let private createActiveRemindersIndex =
        "CREATE INDEX reminders_active_position ON reminders(reminder_position) WHERE status = 'active'"

    [<Literal>]
    let private createActiveSubagentsIndex =
        "CREATE INDEX subagents_active ON subagents(child_thread_id) WHERE status IN ('running', 'cancel_requested')"

    [<Literal>]
    let private createPendingEventsIndex =
        "CREATE INDEX events_pending_by_thread ON events(thread_id, admission_position) WHERE status = 'pending'"

    [<Literal>]
    let private createThreadHistoryIndex =
        "CREATE INDEX history_by_thread ON history(thread_id, history_position)"

    let private createStatements =
        [ createMetadata
          createContentObjects
          createContentValues
          createContentParts
          createAgents
          createDispatcherState
          createSchedulerState
          createSchedulerCursors
          createSchedulerTurns
          createAuthorityRestrictions
          createThreads
          createProfile
          createHistory
          createEvents
          createEventThreadIdentityIndex
          createAdmissions
          createGoals
          createGoalEvidence
          createMemories
          createMemoryEvidence
          createCurrentInputs
          createModelCalls
          createModelAttempts
          createModelContextReads
          createTransitions
          createStateChanges
          createActions
          createActionAttempts
          createActionAttemptConflicts
          createActionChanges
          createReplyDeliveryAttempts
          createSubagents
          createSubagentTools
          createSubagentCommands
          createReminders
          createReminderCommands
          createReminderOccurrences
          createResourceUsage
          createResourceBalances
          createResourceReservations
          createThreadHistoryIndex
          createPendingEventsIndex
          createRecordedModelCallIndex
          createRecordedThreadModelCallIndex
          createRecordedActionsIndex
          createOpenActionsIndex
          createThreadUnfinishedActionsIndex
          createInitialActionAttemptIndex
          createInvocationActionChangeIndex
          createSettlementActionChangeIndex
          createRecoveryExhaustionActionChangeIndex
          createPendingReminderOccurrenceIndex
          createActiveRemindersIndex
          createActiveSubagentsIndex
          createOpenSchedulerTurnIndex
          createSchedulerCandidateTurnsIndex ]

    let private openConnection mode databasePath =
        let builder = SqliteConnectionStringBuilder()
        builder.DataSource <- databasePath
        builder.Mode <- mode
        builder.Pooling <- false
        builder.Cache <- SqliteCacheMode.Private
        let connection = new SqliteConnection(builder.ToString())
        connection.Open()
        connection

    let private execute (connection: SqliteConnection) sql =
        use command = connection.CreateCommand()
        command.CommandText <- sql
        command.ExecuteNonQuery() |> ignore

    let initialize databasePath =
        use connection = openConnection SqliteOpenMode.ReadWrite databasePath
        execute connection "PRAGMA journal_mode=DELETE;"
        execute connection "PRAGMA synchronous=FULL;"
        execute connection "PRAGMA foreign_keys=ON;"

        use transaction = connection.BeginTransaction()

        for statement in createStatements do
            use schema = connection.CreateCommand()
            schema.Transaction <- transaction
            schema.CommandText <- statement
            schema.ExecuteNonQuery() |> ignore

        use metadata = connection.CreateCommand()
        metadata.Transaction <- transaction

        metadata.CommandText <-
            "INSERT INTO store_metadata(singleton, schema_identity, schema_version) VALUES (1, @identity, @version);"

        metadata.Parameters.AddWithValue("@identity", identity) |> ignore
        metadata.Parameters.AddWithValue("@version", version) |> ignore
        metadata.ExecuteNonQuery() |> ignore
        transaction.Commit()

    let private expectedObjects =
        [ "index", "action_attempts_one_initial", Some createInitialActionAttemptIndex
          "index", "action_changes_one_invocation", Some createInvocationActionChangeIndex
          "index", "action_changes_one_recovery_exhausted", Some createRecoveryExhaustionActionChangeIndex
          "index", "action_changes_one_settlement", Some createSettlementActionChangeIndex
          "index", "actions_open_position", Some createOpenActionsIndex
          "index", "actions_recorded_position", Some createRecordedActionsIndex
          "index", "actions_unfinished_by_thread", Some createThreadUnfinishedActionsIndex
          "index", "events_identity_thread", Some createEventThreadIdentityIndex
          "index", "events_pending_by_thread", Some createPendingEventsIndex
          "index", "history_by_thread", Some createThreadHistoryIndex
          "index", "model_calls_one_recorded_per_event", Some createRecordedModelCallIndex
          "index", "model_calls_one_recorded_per_thread", Some createRecordedThreadModelCallIndex
          "index", "reminder_occurrences_one_pending", Some createPendingReminderOccurrenceIndex
          "index", "reminders_active_position", Some createActiveRemindersIndex
          "index", "scheduler_turns_candidate", Some createSchedulerCandidateTurnsIndex
          "index", "scheduler_turns_one_selected", Some createOpenSchedulerTurnIndex
          "index", "subagents_active", Some createActiveSubagentsIndex
          "table", "action_attempt_conflicts", Some createActionAttemptConflicts
          "table", "action_attempts", Some createActionAttempts
          "table", "action_changes", Some createActionChanges
          "table", "actions", Some createActions
          "table", "admissions", Some createAdmissions
          "table", "agents", Some createAgents
          "table", "authority_restrictions", Some createAuthorityRestrictions
          "table", "content_objects", Some createContentObjects
          "table", "content_parts", Some createContentParts
          "table", "content_values", Some createContentValues
          "table", "current_inputs", Some createCurrentInputs
          "table", "dispatcher_state", Some createDispatcherState
          "table", "events", Some createEvents
          "table", "goal_evidence", Some createGoalEvidence
          "table", "goals", Some createGoals
          "table", "history", Some createHistory
          "table", "memories", Some createMemories
          "table", "memory_evidence", Some createMemoryEvidence
          "table", "model_attempts", Some createModelAttempts
          "table", "model_calls", Some createModelCalls
          "table", "model_context_reads", Some createModelContextReads
          "table", "profile", Some createProfile
          "table", "reminder_commands", Some createReminderCommands
          "table", "reminder_occurrences", Some createReminderOccurrences
          "table", "reminders", Some createReminders
          "table", "reply_delivery_attempts", Some createReplyDeliveryAttempts
          "table", "resource_balances", Some createResourceBalances
          "table", "resource_reservations", Some createResourceReservations
          "table", "resource_usage", Some createResourceUsage
          "table", "scheduler_cursors", Some createSchedulerCursors
          "table", "scheduler_state", Some createSchedulerState
          "table", "scheduler_turns", Some createSchedulerTurns
          "table", "state_changes", Some createStateChanges
          "table", "store_metadata", Some createMetadata
          "table", "subagent_commands", Some createSubagentCommands
          "table", "subagent_tools", Some createSubagentTools
          "table", "subagents", Some createSubagents
          "table", "threads", Some createThreads
          "table", "transitions", Some createTransitions ]

    let private hasExactObjects (connection: SqliteConnection) =
        use command = connection.CreateCommand()

        command.CommandText <-
            "SELECT type, name, sql FROM sqlite_schema WHERE name NOT LIKE 'sqlite_%' ORDER BY type, name;"

        use reader = command.ExecuteReader()

        let matches (expectedType, expectedName, expectedSql) =
            reader.Read()
            && String.Equals(reader.GetString(0), expectedType, StringComparison.Ordinal)
            && String.Equals(reader.GetString(1), expectedName, StringComparison.Ordinal)
            && (if reader.IsDBNull 2 then None else Some(reader.GetString 2)) = expectedSql

        List.forall matches expectedObjects && not (reader.Read())

    let private hasExactMetadata (connection: SqliteConnection) =
        use command = connection.CreateCommand()

        command.CommandText <-
            "SELECT singleton, schema_identity, schema_version, typeof(singleton), typeof(schema_identity), typeof(schema_version) FROM store_metadata ORDER BY singleton;"

        use reader = command.ExecuteReader()

        let exact =
            reader.Read()
            && reader.GetInt64(0) = 1L
            && String.Equals(reader.GetString(1), identity, StringComparison.Ordinal)
            && reader.GetInt64(2) = version
            && String.Equals(reader.GetString(3), "integer", StringComparison.Ordinal)
            && String.Equals(reader.GetString(4), "text", StringComparison.Ordinal)
            && String.Equals(reader.GetString(5), "integer", StringComparison.Ordinal)

        exact && not (reader.Read())

    let private passesIntegrityCheck (connection: SqliteConnection) =
        use command = connection.CreateCommand()
        command.CommandText <- "PRAGMA integrity_check;"
        use reader = command.ExecuteReader()

        let valid =
            reader.Read()
            && String.Equals(reader.GetString(0), "ok", StringComparison.Ordinal)

        valid && not (reader.Read())

    let private passesForeignKeyCheck (connection: SqliteConnection) =
        use command = connection.CreateCommand()
        command.CommandText <- "PRAGMA foreign_key_check;"
        use reader = command.ExecuteReader()
        not (reader.Read())

    let validate databasePath =
        use connection = openConnection SqliteOpenMode.ReadOnly databasePath
        execute connection "PRAGMA query_only=ON;"
        execute connection "PRAGMA trusted_schema=OFF;"
        execute connection "PRAGMA foreign_keys=ON;"

        hasExactObjects connection
        && hasExactMetadata connection
        && passesIntegrityCheck connection
        && passesForeignKeyCheck connection
