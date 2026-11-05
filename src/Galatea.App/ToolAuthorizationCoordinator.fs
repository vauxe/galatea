namespace Galatea.App

open System
open System.Threading
open Galatea.Core
open Galatea.Runtime

/// Shared approval lifecycle. The original invocation resumes only after atomic authorization consumption.
type internal ToolAuthorizationCoordinator(store: Store, reviewer: ToolApprovalReviewer option, changed: CallId -> unit)
    =
    let instance = Guid.NewGuid().ToString("N")

    member _.Authorize
        (
            context: OperationContext,
            register: string -> ApprovalMode -> Result<bool, string>,
            cancellation: CancellationToken
        ) =
        task {
            let action = context.callId

            let mode =
                if reviewer.IsSome then
                    ApprovalMode.Model
                else
                    ApprovalMode.User

            match register instance mode with
            | Error reason -> return Error reason
            | Ok needsReview ->
                changed action

                try
                    let! decision =
                        task {
                            if not needsReview then
                                return
                                    { status = "approved"
                                      rationale = "Existing task authorization." }
                            else
                                match reviewer with
                                | Some review -> return! review context action instance cancellation
                                | None ->
                                    do! store.WaitForApprovalAnswer(action, cancellation)

                                    return
                                        { status = "approved"
                                          rationale = "User answer received." }
                        }

                    if needsReview && reviewer.IsSome then
                        store.FinishToolApproval(action, decision) |> Result.defaultWith invalidOp

                    changed action
                    cancellation.ThrowIfCancellationRequested()

                    if not decision.allowed then
                        return Error("Authorization " + decision.status + ": " + decision.rationale)
                    else
                        let! result = store.WaitForToolExecution(context.session, action, instance, cancellation)

                        match result with
                        | Error reason ->
                            store.FinishToolApproval(action, ApprovalDecision.deny reason)
                            |> Result.defaultWith invalidOp
                        | Ok _ -> ()

                        changed action
                        return result
                with
                | :? OperationCanceledException ->
                    store.FinishToolApproval(action, ApprovalDecision.cancelled "Action cancelled before execution.")
                    |> Result.defaultWith invalidOp

                    changed action
                    return raise (OperationCanceledException(cancellation))
                | :? InvalidOperationException as error ->
                    store.FinishToolApproval(action, ApprovalDecision.cancelled error.Message)
                    |> Result.defaultWith invalidOp

                    changed action
                    return Error error.Message
        }

[<RequireQualifiedAccess>]
type ToolAccess =
    | Allow
    | Deny
    | ReviewCall
    | ReviewTask

module internal ToolAuthorizationPolicy =
    let protect
        limits
        (store: Store)
        (coordinator: ToolAuthorizationCoordinator)
        access
        (authority: ToolAuthority)
        (adapter: ToolAdapter)
        =
        if authority.declaration <> adapter.declaration then
            invalidArg "authority" "Tool authority does not match the adapter."

        let refusal reason =
            CallOutcome.Refused(ToolContracts.refusal limits authority.declaration.name "unauthorized" reason)

        { adapter with
            resources =
                fun id request ->
                    if access = ToolAccess.Deny then
                        Error "Tool access is denied by backend policy."
                    else
                        adapter.resources id request
            execute =
                fun context request cancellation ->
                    task {
                        cancellation.ThrowIfCancellationRequested()

                        match access with
                        | ToolAccess.Deny -> return refusal "Tool access is denied by backend policy."
                        | ToolAccess.Allow -> return! adapter.execute context request cancellation
                        | ToolAccess.ReviewCall
                        | ToolAccess.ReviewTask ->
                            match adapter.resources context.callId request with
                            | Error reason -> return refusal reason
                            | Ok _ ->
                                let! authorized =
                                    coordinator.Authorize(
                                        context,
                                        (fun instance mode ->
                                            store.RegisterToolAuthorization(
                                                context.session,
                                                context.callId,
                                                instance,
                                                mode,
                                                authority,
                                                (access = ToolAccess.ReviewTask)
                                            )),
                                        cancellation
                                    )

                                match authorized with
                                | Error reason -> return refusal reason
                                | Ok(AuthorizationAction.Tool(scope, approvedRequest)) when
                                    scope.authority = authority && approvedRequest = request
                                    ->
                                    cancellation.ThrowIfCancellationRequested()
                                    return! adapter.execute context request cancellation
                                | Ok _ -> return refusal "Approved authority does not match this adapter."
                    } }
