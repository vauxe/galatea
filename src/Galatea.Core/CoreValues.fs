namespace Galatea.Core

[<RequireQualifiedAccess>]
type RunKey =
    | Command of commandId: string
    | Input of inputId: string

[<RequireQualifiedAccess>]
type RunStatus =
    | Queued
    | Held
    | Active
    | Answered of answerId: string
    | Failed
    | Interrupted
    | Cancelled

/// The immutable input ID identifies a submission even when its branch is no longer current.
type RunSnapshot =
    {
        storeId: string
        commandId: string
        inputId: string
        sessionId: string
        status: RunStatus
        attempts: int64
    }

[<RequireQualifiedAccess>]
type PermissionMode =
    | Plan
    | Default
    | Bypass

    member this.key =
        match this with
        | PermissionMode.Plan -> "plan"
        | PermissionMode.Default -> "default"
        | PermissionMode.Bypass -> "bypass"

    static member tryOfKey(value: string) : PermissionMode option =
        match value with
        | "plan" -> Some PermissionMode.Plan
        | "default" -> Some PermissionMode.Default
        | "bypass" -> Some PermissionMode.Bypass
        | _ -> None

    static member restrict (parent: PermissionMode) (requested: PermissionMode) : PermissionMode =
        match parent, requested with
        | PermissionMode.Plan, _
        | _, PermissionMode.Plan -> PermissionMode.Plan
        | PermissionMode.Default, _
        | _, PermissionMode.Default -> PermissionMode.Default
        | PermissionMode.Bypass, PermissionMode.Bypass -> PermissionMode.Bypass

[<RequireQualifiedAccess>]
type EscalationPolicy =
    | Auto
    | Ask
    | Deny

    member this.key =
        match this with
        | EscalationPolicy.Auto -> "auto"
        | EscalationPolicy.Ask -> "ask"
        | EscalationPolicy.Deny -> "deny"

    static member tryOfKey(value: string) : EscalationPolicy option =
        match value with
        | "auto" -> Some EscalationPolicy.Auto
        | "ask" -> Some EscalationPolicy.Ask
        | "deny" -> Some EscalationPolicy.Deny
        | _ -> None

    static member restrict (parent: EscalationPolicy) (requested: EscalationPolicy) : EscalationPolicy =
        match parent, requested with
        | EscalationPolicy.Deny, _
        | _, EscalationPolicy.Deny -> EscalationPolicy.Deny
        | EscalationPolicy.Ask, _
        | _, EscalationPolicy.Ask -> EscalationPolicy.Ask
        | EscalationPolicy.Auto, EscalationPolicy.Auto -> EscalationPolicy.Auto

[<RequireQualifiedAccess>]
type WorkspaceAccess =
    | ReadOnly
    | ReadWrite

    member this.key =
        match this with
        | WorkspaceAccess.ReadOnly -> "read_only"
        | WorkspaceAccess.ReadWrite -> "read_write"

    static member tryOfKey(value: string) : WorkspaceAccess option =
        match value with
        | "read_only" -> Some WorkspaceAccess.ReadOnly
        | "read_write" -> Some WorkspaceAccess.ReadWrite
        | _ -> None

type ExtraDir =
    {
        path: string
        access: WorkspaceAccess
    }

[<RequireQualifiedAccess>]
type ToolEffect =
    | ReadOnly
    | IsolatedWrite
    | ControlledNetwork
    | HostOrExternal

[<RequireQualifiedAccess>]
type TodoStatus =
    | Pending
    | InProgress
    | Done
    | Skipped
    | Failed

    member this.key =
        match this with
        | TodoStatus.Pending -> "pending"
        | TodoStatus.InProgress -> "in_progress"
        | TodoStatus.Done -> "done"
        | TodoStatus.Skipped -> "skipped"
        | TodoStatus.Failed -> "failed"

module TodoStatus =
    let values =
        [
            TodoStatus.Pending
            TodoStatus.InProgress
            TodoStatus.Done
            TodoStatus.Skipped
            TodoStatus.Failed
        ]

    let tryOfKey (value: string) : TodoStatus option =
        values |> List.tryFind (fun status -> status.key = value)

type TodoItem = { title: string; status: TodoStatus }

[<RequireQualifiedAccess>]
type WorktreeState =
    | Creating
    | Active
    | Sealed
    | ReclaimPending
    | Reclaimed

    member this.key =
        match this with
        | WorktreeState.Creating -> "creating"
        | WorktreeState.Active -> "active"
        | WorktreeState.Sealed -> "sealed"
        | WorktreeState.ReclaimPending -> "reclaim_pending"
        | WorktreeState.Reclaimed -> "reclaimed"

module WorktreeState =
    let values =
        [
            WorktreeState.Creating
            WorktreeState.Active
            WorktreeState.Sealed
            WorktreeState.ReclaimPending
            WorktreeState.Reclaimed
        ]

    let tryOfKey (value: string) : WorktreeState option =
        values |> List.tryFind (fun state -> state.key = value)
