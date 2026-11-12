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

                let finish decision =
                    let finished = store.FinishToolApproval(action, decision)
                    changed action
                    finished

                try
                    let! decided =
                        task {
                            if not needsReview then
                                return
                                    Ok
                                        { status = ApprovalStatus.Approved
                                          rationale = "Existing task authorization." }
                            else
                                match reviewer with
                                | Some review ->
                                    let! decision = review context action instance cancellation
                                    return Ok decision
                                | None ->
                                    let! answered = store.WaitForApprovalAnswer(action, cancellation)

                                    return
                                        answered
                                        |> Result.map (fun () ->
                                            { status = ApprovalStatus.Approved
                                              rationale = "User answer received." })
                        }

                    match decided with
                    | Error reason ->
                        // The action stopped being active while it waited for an answer.
                        match finish (ApprovalDecision.cancelled reason) with
                        | Ok() -> return Error reason
                        | Error closing -> return Error closing
                    | Ok decision ->

                        let recorded =
                            if needsReview && reviewer.IsSome then
                                store.FinishToolApproval(action, decision)
                            else
                                Ok()

                        changed action
                        cancellation.ThrowIfCancellationRequested()

                        match recorded with
                        | Error reason -> return Error reason
                        | Ok() when not decision.allowed ->
                            return
                                Error(
                                    "Authorization "
                                    + ApprovalStatus.key decision.status
                                    + ": "
                                    + decision.rationale
                                )
                        | Ok() ->
                            let! result = store.WaitForToolExecution(context.session, action, instance, cancellation)

                            match result with
                            | Error reason ->
                                match finish (ApprovalDecision.deny reason) with
                                | Error closing -> return Error closing
                                | Ok() -> return result
                            | Ok _ ->
                                changed action
                                return result
                with
                | :? OperationCanceledException ->
                    finish (ApprovalDecision.cancelled "Action cancelled before execution.")
                    |> ignore

                    return raise (OperationCanceledException(cancellation))
                | :? StoreFailure as failure -> return raise failure
                | failure ->
                    // Close the approval record so the Call cannot wait on it, then report the original failure.
                    finish (ApprovalDecision.cancelled failure.Message) |> ignore
                    return raise failure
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
