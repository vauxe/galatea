namespace Galatea.Runtime

open Galatea.Core

/// Bounded estimate captured when a model request is dispatched.
type internal RequestDiagnostics =
    { estimator: string
      input: ContextEstimate
      output_allowance: int64
      conversation_items: int
      native_envelopes: int }

/// Outcome of a compaction attempt, shown by model diagnostics.
type internal CompactionResult =
    { status: string
      failure: string option
      summary_utf8_bytes: int option
      estimated_input_tokens_after: int64 option
      retained_user_items: int list option
      retained_user_items_more: bool option
      retained_user_count: int option }

/// Typed view of `entries.metadata`. Field names are the stored JSON members that SQL paths name.
[<RequireQualifiedAccess>]
type internal EntryMetadata =
    { digest: string
      byteLength: int64
      source: string option
      parent: CallId option
      name: string
      coveredThrough: int64 option
      history_count: int64 option }

/// Typed view of `calls.metadata`. Members after `name` change as authorization proceeds.
[<RequireQualifiedAccess>]
type internal CallMetadata =
    { digest: string
      byteLength: int64
      parent: CallId option
      name: string
      purpose: string option
      approval: ToolApproval option
      approval_host: string option
      answer_entry: EntryId option
      review_revision: string option
      review_call: CallId option
      execution_call: CallId option
      tool_authority: ToolAuthorization option
      authorization_source: CallId option
      host_workspace: string option
      host_launch: CallId option }

/// Typed view of `observations.metadata`.
[<RequireQualifiedAccess>]
type internal ObservationMetadata =
    { digest: string
      byteLength: int64
      parent: CallId
      name: string
      outcome: string option
      usage: ModelUsage
      startedAt: Instant option
      completedAt: Instant option
      request_diagnostics: RequestDiagnostics option
      compaction_result: CompactionResult option }

/// SQL JSON paths into stored records. `nameof` ties each path to the record member it reads,
/// so a renamed member cannot leave a stale path in SQL.
module internal StorePath =
    let private path (members: string list) = "$." + String.concat "." members
    let private approvalRecord = Unchecked.defaultof<ToolApproval>
    let private authorizationRecord = Unchecked.defaultof<ToolAuthorization>
    let private authorityRecord = Unchecked.defaultof<ToolAuthority>
    let private declarationRecord = Unchecked.defaultof<ToolDeclaration>

    /// `entries.metadata`
    module Entry =
        let private entry = Unchecked.defaultof<EntryMetadata>
        let parent = path [ nameof entry.parent ]
        let source = path [ nameof entry.source ]
        let coveredThrough = path [ nameof entry.coveredThrough ]
        let historyCount = path [ nameof entry.history_count ]

    /// `calls.metadata`
    module Call =
        let private call = Unchecked.defaultof<CallMetadata>
        let name = path [ nameof call.name ]
        let purpose = path [ nameof call.purpose ]
        let approval = path [ nameof call.approval ]
        let approvalStatus = path [ nameof call.approval; nameof approvalRecord.status ]
        let approvalReviewer = path [ nameof call.approval; nameof approvalRecord.reviewer ]

        let approvalRationale =
            path [ nameof call.approval; nameof approvalRecord.rationale ]

        let approvalHost = path [ nameof call.approval_host ]
        let answerEntry = path [ nameof call.answer_entry ]
        let reviewRevision = path [ nameof call.review_revision ]
        let reviewCall = path [ nameof call.review_call ]
        let executionCall = path [ nameof call.execution_call ]
        let toolAuthority = path [ nameof call.tool_authority ]

        let toolAuthorityTaskScope =
            path [ nameof call.tool_authority; nameof authorizationRecord.taskScope ]

        let toolAuthorityIdentity =
            path
                [ nameof call.tool_authority
                  nameof authorizationRecord.authority
                  nameof authorityRecord.identity ]

        let toolAuthorityToolName =
            path
                [ nameof call.tool_authority
                  nameof authorizationRecord.authority
                  nameof authorityRecord.declaration
                  nameof declarationRecord.name ]

        let authorizationSource = path [ nameof call.authorization_source ]
        let hostWorkspace = path [ nameof call.host_workspace ]
        let hostLaunch = path [ nameof call.host_launch ]

    /// `observations.metadata`
    module Observation =
        let private observation = Unchecked.defaultof<ObservationMetadata>
        let outcome = path [ nameof observation.outcome ]
        let requestDiagnostics = path [ nameof observation.request_diagnostics ]
        let compactionResult = path [ nameof observation.compaction_result ]

    /// `sessions.controls`
    module Controls =
        let private controls = Unchecked.defaultof<ControlState>
        let compactRequested = path [ nameof controls.compactRequested ]
        let cancelledThrough = path [ nameof controls.cancelledThrough ]
