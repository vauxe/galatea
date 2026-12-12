module Galatea.Build.ProtocolCodecsGen

open System

// Each # declaration starts a codec. Record and tuple rows use wire[=member] codec,
// prefixed with ? for optional fields and ?wire!default for defaulted fields.
// Union rows use Case wire-tag | fields. A $name wire key refers to a string parameter.
// Semicolons separate fields on the same row. Codec expressions and |> tails are F#.

let private schema =
    """
#raw
let private displayText = J.utf8String SessionSummary.maxDisplayBytes

let handleName =
    J.string
    |> J.refineWith J.patternMismatch (fun value ->
        System.ArgumentNullException.ThrowIfNull(value, "input")
        Galatea.Core.GroupHandle.isValid value)

let nonnegative = J.int64Range 0L System.Int64.MaxValue

let positive = J.int64Range 1L System.Int64.MaxValue

let toolNames =
    J.arrayLength 0 ClientLimits.maxToolNames identity
    |> J.imap Array.toList List.toArray
    |> J.uniqueList

let recordIdentity = J.string |> J.stringPattern @"\S"

let recordId = recordIdentity |> J.tryMap RecordId.tryCreate _.value

#union recordField : RecordField kind
Text text
Reasoning reasoning
Arguments arguments
Diff diff
Part part | index (J.intRange 0 System.Int32.MaxValue |> J.tryMap PartIndex.tryCreate _.value)
#enum providerKind : ProviderKind values
"must be a known model dialect."
#raw
let availableModel = AvailableModel.codec
#union private change (discriminator: string) (field: string) : Change<string> $discriminator
Keep keep
Clear clear
Set set | $field=value identity
#raw
let effortChange = change "action" "value"

#enum sessionRunState : SessionRunState Idle Running Waiting Closed
#enum permissionMode : PermissionMode Plan Default Bypass
#enum escalationPolicy : EscalationPolicy Auto Ask Deny
#enum hostTaskState : HostTaskState Pending Running WaitingForPermission WaitingForAnswer
#raw
let statusCursor = J.utf8String 4096
#record hostTaskStatus : HostTaskStatus
task_id J.string; name displayText; state hostTaskState; ?elapsed_ms J.int64
#record hostSessionStatus : HostSessionStatus
session J.string; selector J.string; ?parent J.string; ?title displayText; workdir displayText; model displayText
state sessionRunState; stepping J.bool; turn_steps J.int; consecutive_tool_failures J.int; tokens_charged J.int64
?budget_limit J.int64; last_activity J.int64; tasks (J.list hostTaskStatus)
#record hostStatusSnapshot : HostStatusSnapshot
instance J.string; pid J.int; uptime_ms J.int64; connected_clients J.int; db_bytes J.int64; wal_bytes J.int64
?sessions_dir_bytes J.int64; leaf_tasks_running J.int; leaf_tasks_pending J.int; leaf_tasks_limit J.int
?cursor statusCursor; sessions (J.list hostSessionStatus)
#record sessionsQuery : SessionsQuery
?query J.string; include_ended J.bool; attention_only J.bool; ?cursor J.string
|> J.imap SessionsQuery.normalize id
#record toolSummary : ToolSummary
action J.string; ?subject J.string; ?outcome J.string

#record historyRange : HistoryRange
offset nonnegative; maximum_bytes=maximumBytes (J.intRange HistoryRange.minBytes HistoryRange.maxBytes)
#record conversationQuery : ConversationQuery
?query J.string; ?around recordId; ?cursor J.string; ?after nonnegative; page_size=pageSize (sizedPage 32)
#union historyReadView : HistoryReadView kind
InputDraft input_draft | record recordId
Context context
RecordText record_text | record recordId; field recordField; range historyRange
Conversation conversation | conversation_query conversationQuery
#record historyRead : HistoryRead
session (J.string |> J.stringPattern @"\S"); view historyReadView

#enum workspaceAccess : WorkspaceAccess ReadOnly ReadWrite
#record extraDir : ExtraDir
path (AbsolutePath.codec |> J.imap _.value AbsolutePath.create); access workspaceAccess
#raw
let extraDirs =
    J.arrayLength 0 ClientLimits.maxExtraDirs extraDir
    |> J.imap Array.toList List.toArray
#record bindingRequest : BindingRequest
?provider identity; ?model identity; ?reasoning_effort!Change.Keep effortChange; ?workdir AbsolutePath.codec
?tools toolNames; ?permission_mode permissionMode; ?escalation escalationPolicy; ?extra_dirs extraDirs
#record idleOverrides : IdleOverrides
?binding bindingRequest; ?max_budget positive
#union controlRequest : ControlRequest kind
Cancel cancel | session J.string; ?input identity
Close close | session J.string
Compact compact | session J.string; ?focus (boundedNonblank ClientLimits.maxFocusUtf8Bytes)
Rewind rewind | session J.string; before_input identity
Fork fork | session J.string; selector identity; ?before_input identity
Budget budget | session J.string; tokens nonnegative
Bind bind | session J.string; change bindingRequest

#enum originKind : OriginKind Session Group
#union inputSource : InputSource kind
User user
Peer peer | origin_kind originKind; id J.string
Task task | task J.string
System system | name J.string
#union historyPart : HistoryPart kind
Text text | text J.string
Image image | reference J.string; media_type J.string; ?byte_length J.int64
Saved saved | reference J.string; preview J.string; ?byte_length J.int64

#enum outcomeKind : OutcomeKind Returned Failed Denied Cancelled Unknown
#record callRecord : CallRecord
id J.string; name J.string; arguments J.string; arguments_complete J.bool; ?subject J.string
#record textPreview : TextPreview
text J.string; complete J.bool
#record outcomeRecord : OutcomeRecord
kind outcomeKind; text J.string; complete J.bool; ?diff textPreview; ?summary J.string
#union toolReply : ToolReply kind
Finished finished | outcome outcomeRecord
Started started | task J.string
#record partsPreview : PartsPreview
parts (J.list historyPart); part_count J.int; complete J.bool
#union messageContent : MessageContent kind
Input input | source inputSource; content partsPreview; queued J.bool
Assistant assistant | content partsPreview; ?reasoning J.string; tool_calls (J.list callRecord)
Result result | call_id J.string; reply toolReply
Summary summary | content textPreview
Notice notice | content textPreview
#record messageSnapshot : MessageSnapshot
session J.string; id recordIdentity; ?parent J.string; sequence J.int64; body messageContent

#union taskRunState : TaskRunState kind
Pending pending
Waiting waiting
Running running
Done done | outcome outcomeRecord
#union taskFactsSnapshot : TaskFactsSnapshot kind
Shell shell | ?exit_code J.int; timed_out J.bool
#record taskSnapshot : TaskSnapshot
session J.string; id J.string; call_id J.string; name J.string; arguments J.string; state taskRunState
?facts taskFactsSnapshot; ?started_at_ms J.int64; summary toolSummary

#tuple providerDto : ProviderDto
kind providerKind; ?base_url J.string; ?key_env J.string; ?key_file J.string; ?auth_file J.string
|> J.tryMap
    (fun (kind, endpoint, env, file, auth) -> ProviderDto.ofFields kind endpoint env file auth)
    (fun value -> value.kind, value.base_url, value.key_env, value.key_file, value.auth_file)
#enum reasoningSummary : ReasoningSummary values
#record modelDto : ModelDto
provider J.string; model J.string; ?max_tokens J.int64; ?context_window J.int64; ?reasoning_effort J.string
?reasoning_summary reasoningSummary
#tuple mcpAuthDto : CredentialSource
?env J.string; ?file J.string
|> J.tryMap (fun (env, file) -> CredentialSource.tryOfFields env file) (fun source ->
    CredentialSource.environment source, CredentialSource.file source)
#tuple mcpHeaderDto : McpHeaderDto
name J.string; ?value J.string; ?env J.string; ?file J.string
|> J.tryMap
    (function
    | name, Some value, None, None ->
        Ok
            {
                name = name
                value = McpHeaderValueDto.Value value
            }
    | name, None, Some env, None ->
        Ok
            {
                name = name
                value = McpHeaderValueDto.Environment env
            }
    | name, None, None, Some file ->
        Ok
            {
                name = name
                value = McpHeaderValueDto.File file
            }
    | _ -> Error "requires exactly one of value, env, and file.")
    (fun header ->
        match header.value with
        | McpHeaderValueDto.Value value -> header.name, Some value, None, None
        | McpHeaderValueDto.Environment env -> header.name, None, Some env, None
        | McpHeaderValueDto.File file -> header.name, None, None, Some file)
#tuple mcpMountDto : McpMountDto
prefix J.string; ?required J.bool; ?read_only J.bool; ?auth mcpAuthDto; ?command J.string; ?args (J.list J.string)
?env (J.list J.string); ?url J.string; ?headers (J.list mcpHeaderDto)
|> J.tryMap
    (function
    | prefix, required, readOnly, None, Some command, args, env, None, None ->
        Ok(McpMountDto.Stdio(prefix, required, readOnly, command, args, env))
    | prefix, required, readOnly, auth, None, None, None, Some url, headers ->
        Ok(McpMountDto.Http(prefix, required, readOnly, url, auth, headers))
    | _, _, _, Some _, Some _, _, _, None, _ -> Error "auth is only supported for HTTP MCP."
    | _, _, _, _, Some _, _, _, None, Some _ -> Error "headers are only supported for HTTP MCP."
    | _, _, _, _, None, Some _, _, Some _, _ -> Error "args is not accepted by HTTP MCP."
    | _, _, _, _, None, _, Some _, Some _, _ -> Error "env is not accepted by HTTP MCP."
    | _ -> Error "needs exactly one of command or url.")
    (fun value ->
        value.prefix,
        value.required,
        value.read_only,
        value.auth,
        value.command,
        value.args,
        value.env,
        value.url,
        value.headers)

#record permissionsDto : PermissionsDto
?mode permissionMode; ?escalation escalationPolicy; ?allow_unsandboxed J.bool; ?allow (J.list J.string); ?ask (J.list J.string)
?deny (J.list J.string); ?classifier_environment (J.list J.string); ?classifier_allow (J.list J.string); ?classifier_block (J.list J.string)
#record hookCommandDto : HookCommandDto
?matcher J.string; command J.string; ?timeout_ms J.int64
#record hooksDto : HooksDto
?pre_tool_use (J.list hookCommandDto); ?post_tool_use (J.list hookCommandDto); ?stop (J.list hookCommandDto)
#record shellDto : ShellDto
?pass_env (J.list J.string)
#record configDto : ConfigDto
?providers (J.map providerDto); ?model modelDto; ?classifier_model modelDto; ?shell shellDto
?mcp (J.list mcpMountDto); ?permissions permissionsDto; ?hooks hooksDto
#union configurationSection : ConfigurationSection kind
Providers providers | ?values (J.map providerDto)
Model model | ?model_dto modelDto
ClassifierModel classifier_model | ?model_dto modelDto
Permissions permissions | ?permissions_dto permissionsDto
Shell shell | ?shell_dto shellDto
Mcp mcp | ?mcp_mount_dto (J.list mcpMountDto)
Hooks hooks | ?hooks_dto hooksDto
#raw
let capabilityQuery = CapabilityQuery.codec

#union settingsRequest : SettingsRequest kind
Get get | ?workdir J.string
Update update | expected_version (J.string |> J.stringPattern @"\S"); sections (J.nonemptyList configurationSection)
Reload reload
Capabilities capabilities | capability_query capabilityQuery
AvailableModels available_models | ?provider ProviderName.codec

#tuple providerSettings : ProviderSettings
provider J.string; kind providerKind; model J.string; base_url J.string; ?key_env J.string; ?key_file J.string
?auth_file J.string; context_window J.int64; ?reasoning_effort J.string
|> J.tryMap
    (fun (provider, kind, model, url, env, file, auth, context, effort) ->
        ProviderDto.ofFields kind (Some url) env file auth
        |> Result.map (fun connection ->
            {
                provider = provider
                connection = ProviderConnection.Resolve connection
                model = model
                context_window = context
                reasoning_effort = effort
            }))
    (fun value ->
        value.provider,
        value.kind,
        value.model,
        value.base_url,
        value.key_env,
        value.key_file,
        value.auth_file,
        value.context_window,
        value.reasoning_effort)
#record projectSettings : ProjectSettings
workdir J.string; ?context_window J.int64; provider J.string; model J.string; ?reasoning_effort J.string
#record providerReadiness : ProviderReadiness
credential_present J.bool; status J.string
#record availableModelsReply : AvailableModelsReply
?provider J.string; models (J.list availableModel)
#record settingsSnapshot : SettingsSnapshot
version J.string; ?saved providerSettings; config configDto; provider_models (J.map (J.list J.string))
provider_readiness (J.map providerReadiness); ?project projectSettings; restart_required J.bool
?notices (J.list J.string)

#record recordTextSlice : RecordTextSlice
record recordId; field recordField; range_start J.int64; range_end J.int64; total_bytes J.int64; complete J.bool
text J.string
#record conversationPage : ConversationPage
?snapshot J.int64; messages (J.list messageSnapshot); tasks (J.list taskSnapshot); ?cursor J.string
#record inputDraft : InputDraft
input J.string; text J.string

#record contextConsumerSnapshot : ContextConsumerSnapshot
label J.string; estimated_tokens J.int64
#record contextSpendSnapshot : ContextSpendSnapshot
input J.int64; output J.int64; cache_read J.int64; cache_write J.int64
#record cacheAuditSnapshot : CacheAuditSnapshot
recorded_turns J.int; comparable_pairs J.int; ?latest_hit_rate J.float; ?overall_hit_rate J.float
total_usage contextSpendSnapshot; estimated_prior_input_shortfall J.int64; notable_shortfalls J.int
#record contextBreakdownSnapshot : ContextBreakdownSnapshot
context_window J.int64; reserved_output J.int64; usable_window J.int64; estimated_input J.int64
anchored_to_reported J.bool; system_instructions_tokens J.int64; builtin_tools_tokens J.int64
mcp_tools_tokens J.int64; user_tokens J.int64; assistant_tokens J.int64; tool_results_tokens J.int64
summary_and_notices_tokens J.int64; microcompacted_results J.int; image_parts J.int
?cache_audit cacheAuditSnapshot; spent contextSpendSnapshot; top_consumers (J.list contextConsumerSnapshot)

#union historyReply : HistoryReply kind
InputDraft input_draft | draft inputDraft
Context context | breakdown contextBreakdownSnapshot
Conversation conversation | page conversationPage
RecordText record_text | slice recordTextSlice
#record hostSnapshot : HostSnapshot
instance J.string; store_id=storeId identity

#record commandIdentity : CommandIdentity
store_id=storeId identity; command_id=commandId identity
#union runKey : RunKey kind
Command command | command_id identity
Input input | input_id identity
#union runRequest : RunRequest kind
Lookup lookup | key runKey
Resume resume | store_id identity; input_id identity
#union runStatus : RunStatus kind
Queued queued
Held held
Active active
Answered answered | answer_id identity
Failed failed
Interrupted interrupted
Cancelled cancelled
#record runSnapshot : RunSnapshot
store_id=storeId identity; command_id=commandId identity; input_id=inputId identity; session_id=sessionId identity
status runStatus; attempts nonnegative

#record bindingSnapshot : BindingSnapshot
?provider J.string; model J.string; ?reasoning_effort J.string; tools (J.list J.string)
permission_mode permissionMode; escalation escalationPolicy
#record contextSnapshot : ContextSnapshot
?estimated_tokens J.int64; window_tokens J.int64
#enum questionKind : QuestionKind Prompt Approval
#record questionSnapshot : QuestionSnapshot
id J.string; kind questionKind; text J.string; options (J.list J.string)
#enum todoStatus : TodoStatus values
#record todoItem : TodoItem
title J.string; status todoStatus

#enum worktreeState : WorktreeState values
#union workspaceSnapshot : WorkspaceSnapshot kind
None none
Dir dir | path J.string; access workspaceAccess
Worktree worktree
    path J.string
    worktree_id J.string
    repo_root J.string
    base_commit J.string
    state worktreeState
    ?diff_summary J.string
    access workspaceAccess

#record sessionDetail : SessionDetail
instance J.string; revision nonnegative; session J.string; ?group_id J.string; selector J.string; ?title J.string
preview J.string; ?parent J.string; root J.string; ?profile J.string; workspace workspaceSnapshot; ?head J.string
state sessionRunState; stepping J.bool; ?question questionSnapshot; ?todos (J.list todoItem)
binding bindingSnapshot; ?budget_limit J.int64; tokens_charged J.int64; context contextSnapshot; ?extra_dirs![] extraDirs
#record sessionSummary : SessionSummary
session J.string; ?group_id J.string; selector J.string; ?title displayText; preview displayText
?parent J.string; state sessionRunState; workspace workspaceSnapshot
#record sessionListEntry : SessionListEntry
summary=snapshot sessionSummary; activity displayText; priority J.int64; last_activity J.int64
#raw
let private sessionEntries =
    J.list sessionListEntry
    |> J.imap (fun rows -> rows, None) fst
    |> J.withCompactBytes snd

let private createSessionPage ((rows, encoded), cursor) = SessionPage(rows, cursor, encoded)

let private sessionPageFields (page: SessionPage) =
    (page.entries, page.EncodedEntries), page.cursor

#tuple sessionPage : SessionPage
entries sessionEntries; ?cursor J.string
|> J.imap createSessionPage sessionPageFields

#record capabilityEntry : CapabilityEntry
name J.string; description J.string; ?description_truncated J.bool; source J.string; selected J.bool
#tuple capabilityPage : CapabilityPage
?session_id identity; entries (J.list capabilityEntry); ?cursor J.string; ?inherited_tools toolNames
|> J.exclusiveFields "session_id" "inherited_tools" (fun (session, _, _, tools) -> session.IsSome && tools.IsSome)
|> J.imap
    (function
    | Some session, entries, cursor, _ -> CapabilityPage.Session(session, entries, cursor)
    | None, entries, cursor, tools -> CapabilityPage.Draft(entries, cursor, tools))
    (fun page -> page.session_id, page.entries, page.cursor, page.inherited_tools)

#record profile : Profile
name profileName; ?display_name identity; ?provider identity; ?model identity; ?reasoning_effort identity
?permission_mode permissionMode; ?escalation escalationPolicy; ?tools toolNames; ?raw_prompt J.bool
system_prompt (J.utf8String ClientLimits.maxInstructionsUtf8Bytes)
#union profileRequest : ProfileRequest kind
List list
Get get | name ProfileName.codec
Save save | profile profile
Delete delete | name ProfileName.codec
#union profileReply : ProfileReply kind
Listed listed | names (J.list profileName)
Found found | profile profile
Saved saved | profile profile
Deleted deleted | name J.string

#enum groupWorkspace : GroupWorkspace None DirRo DirRw Worktree
#record private presetMember : GroupPresetMember
handle handleName; ?role_prompt (boundedNonblank ClientLimits.maxInstructionsUtf8Bytes); ?profile profileName
is_coordinator J.bool; workspace groupWorkspace; ?provider identity; ?model identity
?reasoning_effort!Change.Keep effortChange
#tuple private presetFileMember : GroupPresetMember
handle handleName; ?role_prompt (boundedNonblank ClientLimits.maxInstructionsUtf8Bytes); ?profile profileName
is_coordinator J.bool; workspace groupWorkspace; ?provider identity; ?model identity
?reasoning_effort (J.option identity)
|> J.imap
    (fun (handle, role_prompt, profile, is_coordinator, workspace, provider, model, effort) ->
        {
            handle = handle
            role_prompt = role_prompt
            profile = profile
            is_coordinator = is_coordinator
            workspace = workspace
            provider = provider
            model = model
            reasoning_effort = Change.ofOverride effort
        })
    (fun value ->
        value.handle,
        value.role_prompt,
        value.profile,
        value.is_coordinator,
        value.workspace,
        value.provider,
        value.model,
        Change.toOverride value.reasoning_effort)
#record private groupPresetCodec memberCodec : GroupPreset
name profileName; title identity; members (J.list memberCodec)
#raw
let groupPreset = groupPresetCodec presetMember

let groupPresetFile = groupPresetCodec presetFileMember

#union groupPresetRequest : GroupPresetRequest kind
List list
Get get | name ProfileName.codec
Save save | preset groupPreset
SaveGroup save_group | name ProfileName.codec; group_id identity
Delete delete | name ProfileName.codec
|> J.tryMap GroupPresetRequest.validate id
#union groupPresetReply : GroupPresetReply kind
Listed listed | names (J.list profileName)
Found found | preset groupPreset
Saved saved | preset groupPreset
Deleted deleted | name J.string
#tuple inlineAgentSpec : InlineAgentSpec
handle handleName; ?role_prompt (boundedNonblank ClientLimits.maxInstructionsUtf8Bytes); ?profile profileName
is_coordinator J.bool; workspace groupWorkspace; ?workdir AbsolutePath.codec; ?provider identity; ?model identity
?reasoning_effort!Change.Keep effortChange
|> J.tryMap
    (fun (handle, role_prompt, profile, is_coordinator, workspace, workdir, provider, model, reasoning_effort) ->
        InlineWorkspace.create workspace workdir
        |> Result.map (fun workspace ->
            {
                handle = handle
                role_prompt = role_prompt
                profile = profile
                is_coordinator = is_coordinator
                workspace = workspace
                provider = provider
                model = model
                reasoning_effort = reasoning_effort
            }))
    (fun value ->
        value.handle,
        value.role_prompt,
        value.profile,
        value.is_coordinator,
        value.workspace.kind,
        value.workspace.directory,
        value.provider,
        value.model,
        value.reasoning_effort)

#union groupMemberSpec : GroupMemberSpec kind
ExistingSession existing_session | session_id identity; ?handle handleName; is_coordinator J.bool
InlineAgent inline_agent | spec inlineAgentSpec
#record groupMember : GroupMember
session_id J.string; handle J.string; is_coordinator J.bool; ?worktree_id J.string; workspace groupWorkspace
muted J.bool; ?state sessionRunState; pending_wakes J.int; ?turn_active J.bool; ?question questionSnapshot
#record groupSnapshot : GroupSnapshot
group_id J.string; title J.string; archived J.bool; updated_at J.int64; latest_seq J.int64
members (J.list groupMember)
#record groupSummary : GroupSummary
group_id identity; title displayText; archived J.bool; member_count nonnegative; updated_at J.int64
#raw
let private dispatchHandles =
    J.arrayLength 1 System.Int32.MaxValue handleName
    |> J.imap Array.toList List.toArray

#union groupDispatch : GroupDispatch kind
NoteOnly note_only
Coordinator coordinator
All all
Handles handles | handles dispatchHandles
#tuple groupMessage : GroupMessage
group_id J.string; seq J.int64; id J.string; sender_kind J.string; ?session_id identity; handle J.string
content J.string
|> J.tryMap
    (fun (group, seq, id, kind, session, handle, content) ->
        let sender =
            match kind, session with
            | "user", None when handle = GroupSender.User.handle -> Ok GroupSender.User
            | "system", None when handle = GroupSender.System.handle -> Ok GroupSender.System
            | "agent", Some session ->
                GroupHandle.tryCreate handle
                |> Result.map (fun handle -> GroupSender.Agent(session, handle))
            | _ -> Error "invalid sender_kind, session_id or handle combination."

        sender
        |> Result.map (fun sender ->
            {
                group_id = group
                seq = seq
                id = id
                sender = sender
                content = content
            }))
    (fun row ->
        let kind =
            match row.sender with
            | GroupSender.User -> "user"
            | GroupSender.System -> "system"
            | GroupSender.Agent _ -> "agent"

        row.group_id, row.seq, row.id, kind, row.sender.sessionId, row.sender.handle, row.content)
#record groupHistory : GroupHistory
group_id J.string; messages (J.list groupMessage); ?next_after J.int64

#union groupMemberEdit : GroupMemberEdit kind
Remove remove | session_id identity
SetMuted set_muted | session_id identity; muted J.bool
#raw
let private coordinatorChange = change "kind" "session_id"

#record groupEdit : GroupEdit
?title identity; coordinator coordinatorChange; ?archived J.bool; additions (J.list groupMemberSpec)
members (J.list groupMemberEdit)
#union groupRequest : GroupRequest kind
List list | ?query J.string; ?cursor identity
Create create | title identity; members (J.list groupMemberSpec)
CreateFromPreset create_from_preset | name ProfileName.codec; workdir AbsolutePath.codec
Edit edit | group_id identity; changes groupEdit
Delete delete | group_id identity
Post post
    group_id identity
    content (boundedNonblank (int GroupLimits.maximumContentBytes))
    dispatch groupDispatch
Continue continue | group_id identity
History history | group_id identity; ?after nonnegative
Subscribe subscribe | ?group_id identity
|> J.tryMap GroupRequest.validate id
#union groupReply : GroupReply kind
Listed listed | groups (J.list groupSummary); ?next_cursor identity
Saved saved | group_id J.string
Deleted deleted | group_id J.string
Posted posted | message groupMessage
Continued continued | group_id J.string
History history | page groupHistory
Subscribed subscribed | ?snapshot groupSnapshot

#enum worktreeStatus : WorktreeStatus Creating Active Clean Merged Dirty Unmerged Missing Reclaimed Foreign
#record worktreeSnapshot : WorktreeSnapshot
id J.string; ?owner_session J.string; ?owner_title J.string; repo_root J.string; path J.string
base_commit J.string; state worktreeState; status worktreeStatus; ?ahead_commits J.int; borrowers J.int
?diff_summary J.string; created_at J.int64; updated_at J.int64
#union worktreeRequest : WorktreeRequest kind
List list | ?cursor identity
Apply apply | worktree_id WorktreeId.codec; target_dir (J.utf8String 4096 |> AbsolutePath.refine); reclaim J.bool
Reclaim reclaim | worktree_id WorktreeId.codec
Prune prune | all_sealed J.bool
#record worktreePruneFailure : WorktreePruneFailure
worktree_id J.string; reason J.string
#union worktreeReply : WorktreeReply kind
Listed listed | worktrees (J.list worktreeSnapshot); ?cursor J.string
Applied applied | worktree worktreeSnapshot; target_dir J.string; stat J.string
Reclaimed reclaimed | worktree worktreeSnapshot
Pruned pruned | reclaimed_ids (J.list J.string); skipped_ids (J.list J.string); failed (J.list worktreePruneFailure)

#record sessionSetup : SessionSetup
?workdir AbsolutePath.codec; ?provider identity; ?model identity; ?reasoning_effort!Change.Keep effortChange
?instructions (J.utf8String ClientLimits.maxInstructionsUtf8Bytes); ?profile profileName; ?raw_prompt J.bool
?tools toolNames; ?permission_mode permissionMode; ?escalation escalationPolicy; ?max_budget positive; ?worktree J.bool; ?extra_dirs extraDirs
?title (displayText |> J.stringPattern @"\S")
#union messageTarget : MessageTarget kind
Selector selector | selector identity; setup sessionSetup
Session session | id identity
#tuple messageArgs : _
text (J.utf8String (int ClientLimits.maxMessageUtf8Bytes)); attachments (J.list J.string); context_only J.bool
?require_idle!false J.bool; ?idle_overrides idleOverrides; target messageTarget; ?json_schema J.string
?non_interactive!false J.bool; ?command commandIdentity
|> J.tryMap
    (fun (text, paths, contextOnly, idle, overrides, target, schema, nonInteractive, command) ->
        if not idle && overrides.IsSome then
            Error "idle_overrides requires require_idle to be true."
        else
            let admission =
                if idle then
                    MessageAdmission.RequireIdle overrides
                else
                    MessageAdmission.Default

            Ok(struct (text, paths, contextOnly, admission, target, schema, nonInteractive, command)))
    (fun struct (text, paths, contextOnly, admission, target, schema, nonInteractive, command) ->
        let idle, overrides =
            match admission with
            | MessageAdmission.Default -> false, None
            | MessageAdmission.RequireIdle overrides -> true, overrides

        text, paths, contextOnly, idle, overrides, target, schema, nonInteractive, command)
#record renameRequest : RenameRequest
session_id identity; title J.string

#enum problemCode : ProblemCode InvalidRequest Refused Conflict NotFound ActiveSubtree TooLarge Unavailable Internal
"""

let private malformed row =
    invalidOp $"Invalid protocol codec declaration: {row}"

let private emitEnum binding target cases error =
    let options = cases |> Array.map (fun name -> $"{target}.{name}")
    let joined = String.concat "; " options

    let enumeration =
        match error with
        | [] -> "|> J.enumeration"
        | [ text ] -> $"|> J.enumerationWithError {text}"
        | _ -> malformed binding

    let map = "|> List.map (fun value -> value, value.key)"
    let inlineValues = $"{target}.values {map} {enumeration}"

    [
        $"let {binding} ="
        if cases = [| "values" |] && inlineValues.Length <= 80 then
            $"    {inlineValues}"
        else
            if cases = [| "values" |] then
                $"    {target}.values"
            elif joined.Length <= 76 then
                $"    [ {joined} ]"
            else
                "    ["
                yield! options |> Array.map ((+) "        ")
                "    ]"

            $"    {map}"
            $"    {enumeration}"
    ]

type private Presence =
    | Required
    | Optional
    | Defaulted of string

type private Field =
    {
        Wire: string
        Member: string
        Presence: Presence
        Codec: string
    }

let private split (separator: string) (value: string) =
    value.Split(separator, 2, StringSplitOptions.TrimEntries)

let private words (value: string) =
    value.Split(' ', StringSplitOptions.RemoveEmptyEntries)

let private field row =
    match split " " row with
    | [| name; codec |] when codec <> "" ->
        let optional = name.StartsWith("?", StringComparison.Ordinal)
        let name = if optional then name.Substring(1) else name

        let name, presence =
            match split "!" name with
            | [| name; fallback |] when optional && fallback <> "" -> name, Defaulted fallback
            | [| name |] when optional -> name, Optional
            | [| name |] -> name, Required
            | _ -> malformed row

        let wire, memberName =
            match split "=" name with
            | [| wire; memberName |] -> wire, memberName
            | [| wire |] -> wire, wire
            | _ -> malformed row

        if wire = "" || memberName = "" then
            malformed row

        {
            Wire = wire
            Member = memberName
            Presence = presence
            Codec = codec
        }
    | _ -> malformed row

let private fields (rows: string list) =
    rows
    |> List.collect (fun row -> row.Split(';', StringSplitOptions.TrimEntries) |> Array.toList)
    |> List.map field

let private requireDistinct owner names =
    if List.length (List.distinct names) <> List.length names then
        malformed owner

let private isParameter (value: string) =
    value.StartsWith("$", StringComparison.Ordinal)

let private literal (value: string) =
    if isParameter value then
        value.Substring(1)
    else
        $"\"{value}\""

let private unionCases rows =
    let rec parse (remaining: string list) =
        match remaining with
        | [] -> []
        | row :: rest ->
            let continuation =
                rest
                |> List.takeWhile (fun item -> item.StartsWith(" ", StringComparison.Ordinal))

            let rest = rest |> List.skip continuation.Length
            let parts = split " | " row

            match words parts[0] with
            | [| caseName; tag |] ->
                let inlineFields = if parts.Length = 2 then [ parts[1] ] else []
                (caseName, tag, fields (inlineFields @ continuation)) :: parse rest
            | _ -> malformed row

    parse rows

let private indent lines =
    lines |> List.map (fun line -> if line = "" then "" else "    " + line)

let private wireName index = $"name{index}"
let private slotName index = $"slot{index}"
let private fieldCodec index = $"fieldCodec{index}"
let private fallbackName index = $"fallback{index}"
let private valueName index = $"value{index}"

let private spaced leading trailing sections =
    [
        let mutable previous = leading

        for multiline, lines in sections do
            if previous |> Option.exists (fun wasMultiline -> wasMultiline || multiline) then
                ""

            yield! lines
            previous <- Some multiline

        if previous = Some true && trailing then
            ""
    ]

let private valueBinding name expression =
    let line = $"let {name} = {expression}"

    if line.Length <= 84 then
        false, [ line ]
    else
        true, [ $"let {name} ="; $"    {expression}" ]

let private boundFields fields =
    [
        for index, field in fields do
            valueBinding (fieldCodec index) field.Codec

            match field.Presence with
            | Defaulted fallback ->
                valueBinding (fallbackName index) $"J.validatedFallback {fieldCodec index} {fallback}"
            | _ -> ()
    ]
    |> spaced (Some false) false

let private names wires =
    [
        for index, wire in List.indexed wires do
            $"let {wireName index} = JsonEncodedText.Encode {literal wire}"
    ]

let private writeField slots index field value =
    let wire = literal field.Wire
    let name = wireName (Map.find field.Wire slots)
    let codec = fieldCodec index

    let write value =
        [ $"J.writeName w {wire} {name}"; $"J.encode {codec} w {value}" ]

    match field.Presence with
    | Required -> write value
    | Optional ->
        [
            $"match {value} with"
            "| Some item ->"
            yield! indent (write "item")
            "| None -> ()"
        ]
    | Defaulted _ -> [ $"if {value} <> {fallbackName index} then"; yield! indent (write value) ]

let private emitFields slots valueFor leading trailing fields =
    fields
    |> List.map (fun (index, field) -> field.Presence <> Required, writeField slots index field (valueFor index field))
    |> spaced (Some leading) trailing

// Presence is checked after decoding field values, in the order of the original object codec.
let private readFields slots fields finish =
    let required = fields |> List.filter (fun (_, field) -> field.Presence = Required)

    let readers =
        [
            for index, field in List.rev fields do
                let wire = literal field.Wire
                let slot = slotName (Map.find field.Wire slots)
                let codec = fieldCodec index
                let value = valueName index

                let read =
                    match field.Presence with
                    | Required -> $"J.readPresent path {wire} {codec}"
                    | Optional -> $"J.readOptional path {wire} {codec}"
                    | Defaulted _ -> $"J.readDefault path {wire} {codec} {fallbackName index}"

                valueBinding value $"{read} {slot} &failure"
        ]

    [
        yield! spaced None (not (List.isEmpty required)) readers

        for _, field in required do
            let slot = slotName (Map.find field.Wire slots)
            $"J.checkRequired path {literal field.Wire} {slot} &failure"

        ""
        "match failure with"
        "| ValueSome detail -> Error detail"
        yield! finish "| ValueNone ->"
    ]

let private scan wires ordered =
    [
        for index in 0 .. List.length wires - 1 do
            $"let mutable {slotName index} = ValueNone"

            if Set.contains index ordered then
                $"let mutable order{index} = Int32.MaxValue"

        "let mutable firstUnknown = null"
        "let mutable otherUnknown = null"
        "let mutable failure = ValueNone"

        if not (Set.isEmpty ordered) then
            "let mutable unknownOrder = Int32.MaxValue"
            "let mutable order = 0"

        "let mutable properties = element.EnumerateObject()"
        ""
        "while failure.IsNone && properties.MoveNext() do"
        "    let property = properties.Current"
        ""
        "    if not (StrictJson.validPropertyName property) then"
        "        failure <- J.invalidPropertyName path"

        for index, wire in List.indexed wires do
            let name = literal wire
            // EncodedUtf8Bytes can escape characters that NameEquals compares as plain UTF-8.
            let propertyName =
                if wire |> Seq.forall (fun c -> Char.IsAsciiLetterOrDigit c || c = '_') then
                    $"{wireName index}.EncodedUtf8Bytes"
                else
                    name

            $"    elif property.NameEquals {propertyName} then"

            if Set.contains index ordered then
                $"        order{index} <- order"

            $"        failure <- J.storeField path {name} property.Value &{slotName index}"

        "    else"

        if not (Set.isEmpty ordered) then
            "        if isNull firstUnknown then"
            "            unknownOrder <- order"
            ""

        "        failure <- J.storeUnknown path property &firstUnknown &otherUnknown"

        if not (Set.isEmpty ordered) then
            ""
            "    order <- order + 1"

        ""
        "match failure with"
        "| ValueSome detail -> Error detail"
        "| ValueNone ->"
    ]

let private knownOnly firstUnknown slots payload finish =
    [
        $"match {firstUnknown} with"

        if List.isEmpty payload then
            yield! finish "| null ->"
        else
            "| null ->"
            yield! indent (readFields slots payload finish)

        "| name -> J.fieldError path name \"is not a known field\""
    ]

let private reader wires ordered read =
    [
        "let read path (element: JsonElement) ="
        "    if element.ValueKind <> JsonValueKind.Object then"
        "        J.error path \"must be an object\""
        "    else"
        yield! indent (indent (scan wires ordered @ indent read))
    ]

let private tupleExpression values =
    match values with
    | [] -> "()"
    | [ value ] -> value
    | values -> "(" + String.concat ", " values + ")"

let private asArgument (value: string) =
    if value.StartsWith("(", StringComparison.Ordinal) then
        value
    else
        " " + value

let private returnValue width expression head =
    let result = "Ok" + expression
    let line = $"{head} {result}"

    if width + line.Length <= 120 then
        [ line ]
    else
        [ head; $"    {result}" ]

let private emitObject isRecord target payload =
    let indexed = List.indexed payload
    let wires = payload |> List.map _.Wire
    requireDistinct target wires
    let slots = wires |> List.mapi (fun index wire -> wire, index) |> Map.ofList
    let variables = indexed |> List.map (fst >> valueName)

    let writePattern =
        if isRecord then
            $"(value: {target})"
        else
            tupleExpression variables

    let get index field =
        if isRecord then
            $"value.{field.Member}"
        else
            valueName index

    let construct (head: string) =
        if isRecord then
            let members =
                indexed
                |> List.map (fun (index, field) -> $"{field.Member} = {valueName index}")

            let joined = String.concat "; " members

            if joined.Length + 4 <= 40 then
                [ $"{head} Ok {{ {joined} }}" ]
            else
                [
                    head
                    "    Ok"
                    "        {"
                    yield! indent (indent (indent members))
                    "        }"
                ]
        else
            returnValue 20 (tupleExpression variables |> asArgument) head

    [
        yield! names wires
        yield! boundFields indexed
        ""
        $"let write (w: Utf8JsonWriter) {writePattern} ="
        "    w.WriteStartObject()"
        yield! indent (emitFields slots get false true indexed)
        "    w.WriteEndObject()"
        ""
        yield! reader wires Set.empty (knownOnly "firstUnknown" slots indexed construct)
        ""
        "J.codec write read"
    ]

let private emitUnion target tag rows =
    let caseType = (split "<" target)[0]
    let parsed = unionCases rows

    if List.isEmpty parsed then
        malformed target

    requireDistinct target (parsed |> List.map (fun (_, value, _) -> value))

    for _, _, payload in parsed do
        requireDistinct target (tag :: (payload |> List.map _.Wire))

    let fields =
        parsed
        |> List.collect (fun (_, _, payload) -> payload)
        |> List.distinctBy (fun field -> field.Wire, field.Presence, field.Codec)

    let indexed = List.indexed fields

    let fieldIndices =
        indexed
        |> List.map (fun (i, f) -> (f.Wire, f.Presence, f.Codec), i)
        |> Map.ofList

    let wires = tag :: (fields |> List.map _.Wire |> List.distinct)
    let slots = wires |> List.mapi (fun index wire -> wire, index) |> Map.ofList

    let cases =
        parsed
        |> List.map (fun (name, value, payload) ->
            let fields =
                payload
                |> List.map (fun f -> Map.find (f.Wire, f.Presence, f.Codec) fieldIndices, f)

            let all = payload |> List.map _.Wire |> Set.ofList |> Set.add tag
            let inactive = wires |> List.filter (fun wire -> not (Set.contains wire all))
            ($"{caseType}.{name}", value, fields, inactive))

    let ordered =
        cases
        |> List.collect (fun (_, _, _, inactive) -> inactive)
        |> List.map (fun wire -> Map.find wire slots)
        |> Set.ofList

    let pattern qualified payload =
        match payload with
        | [] -> qualified
        | _ ->
            qualified
            + (payload |> List.map (fst >> valueName) |> tupleExpression |> asArgument)

    let write =
        [
            $"let write (w: Utf8JsonWriter) (value: {target}) ="
            "    w.WriteStartObject()"
            ""
            "    match value with"

            for index, (qualified, tagValue, payload, _) in List.indexed cases do
                $"    | {pattern qualified payload} ->"
                "        if isNull w.Options.Encoder then"
                $"            w.WriteString({wireName 0}, encodedTag{index})"
                "        else"
                $"            w.WriteString({literal tag}, {literal tagValue})"

                if not (List.isEmpty payload) then
                    let requiredFirst = (List.head payload |> snd).Presence = Required

                    yield!
                        indent (indent (emitFields slots (fun index _ -> valueName index) requiredFirst false payload))

            ""
            "    w.WriteEndObject()"
        ]

    let read =
        [
            $"match J.requireField path {literal tag} J.string {slotName 0} with"
            "| Error detail -> Error detail"

            for qualified, tagValue, payload, inactive in cases do
                $"| Ok {literal tagValue} ->"

                let firstUnknown =
                    if List.isEmpty inactive then
                        "firstUnknown"
                    else
                        "firstInactive"

                if not (List.isEmpty inactive) then
                    "    let mutable firstInactive = firstUnknown"
                    "    let mutable firstOrder = unknownOrder"

                    for wire in inactive do
                        let index = Map.find wire slots
                        $"    J.keepEarlierField order{index} {literal wire} &firstOrder &firstInactive"

                    ""

                let finish = returnValue 24 $"({pattern qualified payload})"
                yield! indent (knownOnly firstUnknown slots payload finish)

            $"| Ok _ -> J.fieldError path {literal tag} \"is not a known case\""
        ]

    [
        yield! names wires

        for index, (_, value, _, _) in List.indexed cases do
            $"let encodedTag{index} = JsonEncodedText.Encode {literal value}"

        yield! boundFields indexed

        // The property scanner shares one slot per wire key across all cases.
        for index, wire in List.indexed wires do
            for previous in List.take index wires do
                if isParameter wire || isParameter previous then
                    ""
                    $"if {literal previous} = {literal wire} then"

                    if previous = tag then
                        "    invalidArg \"tag\" \"Tag collides with a field.\""
                    else
                        "    invalidArg \"name\" \"Duplicate codec field.\""

        ""
        yield! write
        ""
        yield! reader wires ordered read
        ""
        "J.codec write read"
    ]

let private declaration header =
    match split " : " header with
    | [| declaration; shape |] ->
        match split " " declaration, words shape with
        | [| kind; binding |], parts when parts.Length > 0 -> kind, binding, parts[0], parts[1..]
        | _ -> malformed header
    | _ -> malformed header

let private emitBlock (block: string) =
    match block.TrimEnd('\n').Split('\n') |> Array.toList with
    | "raw" :: body -> body
    | header :: body ->
        let kind, binding, target, options = declaration header

        let spec =
            body
            |> List.takeWhile (fun line -> not (line.StartsWith("|>", StringComparison.Ordinal)))

        let tail = body |> List.skip spec.Length

        let emit lines =
            let declaration = binding.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries)

            let hasArguments =
                declaration.Length > 2
                || (declaration.Length = 2 && declaration[0] <> "private")

            let colon = if hasArguments then " :" else ":"

            let lines =
                match tail with
                | [ rule ] -> (List.take (List.length lines - 1) lines) @ [ List.last lines + " " + rule ]
                | _ -> lines @ tail

            [ $"let {binding}{colon} J.Codec<{target}> ="; yield! indent lines ]

        match kind, options with
        | "enum", cases when cases.Length > 0 -> emitEnum binding target cases body
        | "union", [| tag |] -> emit (emitUnion target tag spec)
        | "record", [||] -> emit (emitObject true target (fields spec))
        | "tuple", [||] -> emit (emitObject false target (fields spec))
        | _ -> malformed header
    | [] -> malformed block

let render () =
    let header =
        "// <auto-generated> Generated by tools/Build --target protocol-codecs. Edit tools/Build/ProtocolCodecsGen.fs instead. </auto-generated>\n"
        + "module internal Galatea.Protocol.ProtocolCodecs\n\nopen System\nopen System.Text.Json\nopen Galatea.App.Common\nopen Galatea.Core\n\nmodule J = JsonCodec\n\nopen ProtocolFields"

    schema.Replace("\r\n", "\n", StringComparison.Ordinal).Split("\n#", StringSplitOptions.RemoveEmptyEntries)
    |> Array.map (emitBlock >> String.concat "\n")
    |> Array.append [| header |]
    |> String.concat "\n\n"
    |> fun code -> code + "\n"
