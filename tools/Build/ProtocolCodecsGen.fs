module Galatea.Build.ProtocolCodecsGen

open System

// Each # declaration starts a codec. Record and tuple rows use wire[=member] codec,
// prefixed with ? for optional fields and ?wire!default for defaulted fields.
// Union rows use Case wire-tag | fields. $name refers to a parameter and @name inserts a pipeline step.
// Semicolons separate fields on the same row. Codec expressions and |> tails are F#.
// The optional `with` clause supplies a constructor for a parameterized record.

let private schema =
    """
#raw
let private displayText = J.utf8String SessionSummary.maxDisplayBytes

let handleName =
    J.string
    |> J.refineWith J.patternMismatch (fun value ->
        System.ArgumentNullException.ThrowIfNull(value, "input")
        Galatea.GroupHandle.isValid value)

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
#union private change discriminator field : Change<string> $discriminator
Keep keep
Clear clear
Set set | $field=value identity
#raw
let effortChange = change "action" "value"

#enum sessionRunState : SessionRunState Idle Running Waiting Closed
#enum sessionPermissionMode : SessionPermissionMode Auto Ask Plan Bypass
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

#record bindingRequest : BindingRequest
?provider identity; ?model identity; ?reasoning_effort!Change.Keep effortChange; ?workdir AbsolutePath.codec
?tools toolNames; ?permission_mode sessionPermissionMode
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
#tuple mcpMountDto : McpMountDto
prefix J.string; ?required J.bool; ?auth mcpAuthDto; ?command J.string; ?args (J.list J.string)
?env (J.list J.string); ?url J.string
|> J.tryMap
    (function
    | prefix, required, None, Some command, args, env, None ->
        Ok(McpMountDto.Stdio(prefix, required, command, args, env))
    | prefix, required, auth, None, None, None, Some url -> Ok(McpMountDto.Http(prefix, required, url, auth))
    | _, _, Some _, Some _, _, _, None -> Error "auth is only supported for HTTP MCP."
    | _, _, _, None, Some _, _, Some _ -> Error "args is not accepted by HTTP MCP."
    | _, _, _, None, _, Some _, Some _ -> Error "env is not accepted by HTTP MCP."
    | _ -> Error "needs exactly one of command or url.")
    (fun value -> value.prefix, value.required, value.auth, value.command, value.args, value.env, value.url)

#record permissionsDto : PermissionsDto
?mode sessionPermissionMode; ?allow_unsandboxed J.bool; ?allow (J.list J.string); ?ask (J.list J.string)
?deny (J.list J.string)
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
instance J.string

#record bindingSnapshot : BindingSnapshot
?provider J.string; model J.string; ?reasoning_effort J.string; tools (J.list J.string)
permission_mode sessionPermissionMode
#record contextSnapshot : ContextSnapshot
?estimated_tokens J.int64; window_tokens J.int64
#enum questionKind : QuestionKind Prompt Approval
#record questionSnapshot : QuestionSnapshot
id J.string; kind questionKind; text J.string; options (J.list J.string)
#enum todoStatus : TodoStatus values
#record todoItemSnapshot : TodoItemSnapshot
title J.string; status todoStatus

#enum snapshotAccess : SnapshotAccess ReadOnly ReadWrite
#enum snapshotWorktreeState : SnapshotWorktreeState Creating Active Sealed ReclaimPending Reclaimed
#union workspaceSnapshot : WorkspaceSnapshot kind
None none
Dir dir | path J.string; access snapshotAccess
Worktree worktree
    path J.string
    worktree_id J.string
    repo_root J.string
    base_commit J.string
    state snapshotWorktreeState
    ?diff_summary J.string
    access snapshotAccess

#record sessionDetail : SessionDetail
instance J.string; revision nonnegative; session J.string; ?group_id J.string; selector J.string; ?title J.string
preview J.string; ?parent J.string; root J.string; ?profile J.string; workspace workspaceSnapshot; ?head J.string
state sessionRunState; stepping J.bool; ?question questionSnapshot; ?todos (J.list todoItemSnapshot)
binding bindingSnapshot; ?budget_limit J.int64; tokens_charged J.int64; context contextSnapshot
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
?permission_mode sessionPermissionMode; ?tools toolNames; ?raw_prompt J.bool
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
#raw
let private constructGroupAgent constructWorkspace readEffort handle role_prompt profile is_coordinator =
    constructWorkspace (fun workspace provider model reasoning_effort ->
        {
            handle = handle
            role_prompt = role_prompt
            profile = profile
            is_coordinator = is_coordinator
            workspace = workspace
            provider = provider
            model = model
            reasoning_effort = readEffort reasoning_effort
        })
#record private groupAgentCodec constructWorkspace workspaceFields readEffort effortField : GroupAgentSpec<'Workspace> with constructGroupAgent constructWorkspace readEffort
handle handleName; ?role_prompt (boundedNonblank ClientLimits.maxInstructionsUtf8Bytes); ?profile profileName
is_coordinator J.bool; @workspaceFields; ?provider identity; ?model identity
@effortField
#raw
let private wireEffort fields =
    fields
    |> J.optDefault "reasoning_effort" Change.Keep effortChange (fun (x: GroupAgentSpec<_>) -> x.reasoning_effort)
#raw
let private presetMemberCodec readEffort effortField =
    groupAgentCodec
        id
        (J.req "workspace" groupWorkspace (fun (x: GroupPresetMember) -> x.workspace))
        readEffort
        effortField
#record private groupPresetCodec readEffort effortField : GroupPreset
name profileName; title identity; members (J.list (presetMemberCodec readEffort effortField))
#raw
let groupPreset = groupPresetCodec id wireEffort

let groupPresetFile =
    groupPresetCodec
        Change.ofOverride
        (J.opt "reasoning_effort" (J.option identity) (fun (x: GroupPresetMember) ->
            Change.toOverride x.reasoning_effort))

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
#raw
let inlineAgentSpec: J.Codec<InlineAgentSpec> =
    groupAgentCodec
        (fun build workspace workdir -> build (workspace, workdir))
        (fun fields ->
            fields
            |> J.req "workspace" groupWorkspace (_.workspace >> fst)
            |> J.opt "workdir" AbsolutePath.codec (_.workspace >> snd))
        id
        wireEffort
    |> J.tryMap
        (fun member_ ->
            let workspace, workdir = member_.workspace
            InlineWorkspace.create workspace workdir |> Result.map member_.WithWorkspace)
        (fun member_ -> member_.WithWorkspace(member_.workspace.kind, member_.workspace.directory))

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
#record groupEdit : GroupEdit
?title identity; coordinator (change "kind" "session_id"); ?archived J.bool; additions (J.list groupMemberSpec)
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
base_commit J.string; state snapshotWorktreeState; status worktreeStatus; ?ahead_commits J.int; borrowers J.int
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
?tools toolNames; ?permission_mode sessionPermissionMode; ?max_budget positive
#union messageTarget : MessageTarget kind
Selector selector | selector identity; setup sessionSetup
Session session | id identity
#record renameRequest : RenameRequest
session_id identity; title J.string

#enum problemCode : ProblemCode InvalidRequest Refused Conflict NotFound ActiveSubtree TooLarge Unavailable Internal
"""

type private Presence =
    | Required
    | Optional
    | Defaulted of string
    | Pipeline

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

let private malformed row =
    invalidOp $"Invalid protocol codec declaration: {row}"

let private field row =
    match split " " row with
    | [| step |] when step.StartsWith("@", StringComparison.Ordinal) && step.Length > 1 ->
        {
            Wire = ""
            Member = ""
            Presence = Pipeline
            Codec = step.Substring(1)
        }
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

let private literal (value: string) =
    if value.StartsWith("$", StringComparison.Ordinal) then
        value.Substring(1)
    else
        $"\"{value}\""

let private emitField indent getter field =
    let wire = literal field.Wire

    let op, args =
        match field.Presence with
        | Required -> "J.req", [ wire; field.Codec; getter ]
        | Optional -> "J.opt", [ wire; field.Codec; getter ]
        | Defaulted fallback -> "J.optDefault", [ wire; fallback; field.Codec; getter ]
        | Pipeline -> field.Codec, []

    let pipe = $"{indent}|> {op}"
    let line = String.concat " " (pipe :: args)

    if line.Length <= 120 then
        line
    else
        String.concat $"\n{indent}    " (pipe :: args)

let private tupleFields indent all =
    all
    |> List.mapi (fun index field ->
        let getter =
            match all.Length with
            | 1 -> "id"
            | 2 -> if index = 0 then "fst" else "snd"
            | _ ->
                let pattern =
                    all
                    |> List.mapi (fun i f -> if i = index then f.Member else "_")
                    |> String.concat ", "

                $"(fun ({pattern}) -> {field.Member})"

        emitField indent getter field)

// The generated constructors follow the widths in the pinned Fantomas configuration.
let private lambda (indent: string) names (body: string list) =
    let args = String.concat " " names
    let head = $"(fun {args} ->"
    let short = $"{indent}J.record {head}"

    match body with
    | [ item ] when short.Length + item.Length + 2 <= 120 -> [ $"{short} {item})" ]
    | _ ->
        let opening, padding =
            if short.Length <= 120 then
                [ short ], indent + "    "
            else
                let width = indent + "        "
                let args = String.concat $"\n{width}" names
                let long = $"{indent}    {head}"

                let signature =
                    if long.Length <= 120 then
                        long
                    else
                        $"{indent}    (fun\n{width}{args} ->"

                [ $"{indent}J.record"; signature ], width

        let body = String.concat $"\n{padding}" body
        opening @ [ $"{padding}{body})" ]

let private tupleConstructor indent (all: Field list) =
    let names = all |> List.map _.Member

    match names with
    | [] -> [ $"{indent}J.record ()" ]
    | [ _ ] -> [ $"{indent}J.record id" ]
    | _ -> lambda indent names [ String.concat ", " names ]

let private recordPipeline target (constructor: string option) all =
    let names = all |> List.map _.Member
    let members = names |> List.map (fun name -> $"{name} = {name}")
    let inlineRecord = "{ " + String.concat "; " members + " }"

    let body =
        if inlineRecord.Length <= 40 then
            [ inlineRecord ]
        else
            "{" :: List.map ((+) "    ") members @ [ "}" ]

    let construct =
        match constructor with
        | None -> lambda "    " names body
        | Some expr -> [ $"    J.record ({expr})" ]

    [
        yield! construct
        for i, field in List.indexed all do
            let getter =
                if i = 0 || constructor.IsSome then
                    $"(fun (x: {target}) -> x.{field.Member})"
                else
                    $"_.{field.Member}"

            emitField "    " getter field
    ]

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

let private emitUnion target tag rows =
    let caseType = (split "<" target)[0]
    let cases = unionCases rows
    let tag = literal tag
    let readers = cases |> List.map (fun (name, _, _) -> $"case{name}")
    let inlineReaders = String.concat "; " readers
    let tagged = $"    J.tagged {tag} [ {inlineReaders} ] (function"
    let inlineTag = tagged.Length <= 120 && inlineReaders.Length <= 76

    [
        for name, value, payload in cases do
            let value = literal value
            let qualified = $"{caseType}.{name}"
            let binding = $"    let case{name}, write{name} ="
            let constructor = tupleConstructor "        " payload

            let inject =
                if List.isEmpty payload then
                    $"(fun () -> {qualified})"
                else
                    qualified

            let pipeline =
                constructor
                @ tupleFields "        " payload
                @ [ $"        |> J.case {value} {inject}" ]

            let inlinePipeline =
                pipeline |> List.map (fun line -> line.Trim()) |> String.concat " "

            if List.isEmpty payload && binding.Length + inlinePipeline.Length + 1 <= 88 then
                $"{binding} {inlinePipeline}"
            else
                binding

                if inlinePipeline.Length <= 80 then
                    $"        {inlinePipeline}"
                else
                    yield! pipeline

            ""

        if inlineTag then
            tagged
        else
            "    J.tagged"
            $"        {tag}"
            "        ["
            yield! readers |> List.map (fun name -> $"            {name}")
            "        ]"
            "        (function"

        for index, (name, _, payload) in List.indexed cases do
            let qualified = $"{caseType}.{name}"

            let pattern, value =
                match payload |> List.map _.Member with
                | [] -> qualified, "()"
                | [ arg ] -> $"{qualified} {arg}", arg
                | args ->
                    let items = String.concat ", " args
                    let tuple = $"({items})"
                    $"{qualified}{tuple}", tuple

            let indent = if inlineTag then "        " else "         "
            let tail = if index = cases.Length - 1 then ")" else ""
            let branch = $"{indent}| {pattern} ->"
            let write = $"write{name} {value}{tail}"

            let space =
                if branch.Length + 1 + write.Length <= 120 then
                    " "
                else
                    $"\n{indent}    "

            $"{branch}{space}{write}"
    ]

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

let private declaration header =
    match split " : " header with
    | [| declaration; shape |] ->
        match split " " declaration, words shape with
        | [| kind; binding |], parts when parts.Length > 0 -> kind, binding, parts[0], parts[1..]
        | _ -> malformed header
    | _ -> malformed header

let private signature binding target =
    let annotation = $": J.Codec<{target}> ="

    match words binding |> Array.toList with
    | [ _ ] -> [ $"let {binding}{annotation}" ]
    | "private" :: name :: args when binding.Length + annotation.Length + 5 > 120 ->
        [
            $"let private {name}"
            yield! List.map ((+) "    ") args
            $"    {annotation}"
        ]
    | _ -> [ $"let {binding} {annotation}" ]

let private emitBlock (block: string) =
    match block.TrimEnd('\n').Split('\n') |> Array.toList with
    | "raw" :: body -> body
    | header :: body ->
        let kind, binding, target, options = declaration header

        let spec =
            body
            |> List.takeWhile (fun line -> not (line.StartsWith("|>", StringComparison.Ordinal)))

        let tail =
            body
            |> List.skip spec.Length
            |> List.map (fun line -> if line = "" then "" else $"    {line}")

        let objectCodec pipeline =
            signature binding target @ pipeline @ [ "    |> J.objectCodec" ] @ tail

        match kind, options with
        | "enum", cases when cases.Length > 0 -> emitEnum binding target cases body
        | "union", [| tag |] -> signature binding target @ emitUnion target tag spec @ tail
        | "record", [||] -> objectCodec (recordPipeline target None (fields spec))
        | "record", args when args.Length > 1 && args[0] = "with" ->
            objectCodec (recordPipeline target (Some(String.concat " " args[1..])) (fields spec))
        | "tuple", [||] ->
            let payload = fields spec
            objectCodec (tupleConstructor "    " payload @ tupleFields "    " payload)
        | _ -> malformed header
    | [] -> malformed block

let render () =
    let header =
        "// <auto-generated> Generated by tools/Build --target protocol-codecs. Edit tools/Build/ProtocolCodecsGen.fs instead. </auto-generated>\n"
        + "module internal Galatea.Protocol.ProtocolCodecs\n\nopen Galatea.App.Common\n\nmodule J = JsonCodec\n\nopen ProtocolFields"

    schema.Replace("\r\n", "\n", StringComparison.Ordinal).Split("\n#", StringSplitOptions.RemoveEmptyEntries)
    |> Array.map (emitBlock >> String.concat "\n")
    |> Array.append [| header |]
    |> String.concat "\n\n"
    |> fun code -> code + "\n"
