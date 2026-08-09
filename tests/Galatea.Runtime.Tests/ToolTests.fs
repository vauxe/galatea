module Galatea.Runtime.ToolTests

open System
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Core
open Galatea.Runtime
open Galatea.Runtime.OperationTests

let private requireOk label =
    function
    | Ok value -> value
    | Error error -> failtestf "%s failed: %A" label error

let private resourceLimit maximum protectedUnits =
    ResourceLimit.tryCreate maximum protectedUnits |> requireOk "resource limit"

let private actionResourceLimits =
    ActionResourceLimits.tryCreate
        (resourceLimit 100_000_000L 1_000_000L)
        (resourceLimit 3_600_000L 600_000L)
        (resourceLimit 100L 16L)
        (resourceLimit 100_000_000L 1_000_000L)
        60_000L
        100_000L
    |> requireOk "action resource limits"

let private owner =
    DispatcherOwner.tryCreate "tool-dispatcher" |> requireOk "dispatcher owner"

let private toolPolicy () =
    let actionBinding =
        ActionBinding.tryCreate "fake-tool" (digest "b") "test-authority" "test-credential"
        |> requireOk "action binding"

    let repeatability =
        Repeatability.tryDeduplicated "the action identity is the adapter idempotency key"
        |> requireOk "repeatability"

    let attemptLimits =
        ActionAttemptLimits.tryCreate 4096L 4096L 2L 1L |> requireOk "attempt limits"

    let reservation =
        ActionReservation.tryCreate 65_536L 16_384L 16_384L |> requireOk "reservation"

    let conflicts = ConflictScope.tryKnown 0 [] |> requireOk "empty conflict scope"

    ToolPolicy.tryCreate
        ActionEffectKind.Mutating
        actionBinding
        repeatability
        conflicts
        RecoveryRule.ReconcileOnly
        attemptLimits
        actionResourceLimits
        reservation
        None
    |> requireOk "tool policy"

let private firstText value =
    match StateContent.content value with
    | AgentContent.Text text :: _ -> ExactText.value text
    | _ -> failtest "expected text content"

let ``generic dispatch records exact outcomes and reconciles the same running action`` () =
    let agent, actions =
        createToolActionsFor
            [ "completed"
              "running"
              "refused"
              "uncertain"
              "authorized-gap"
              "recovery-gap" ]

    let baselineResources = Resources.snapshot agent |> requireOk "baseline resources"

    let contractKey =
        ToolContractKey.create
            (ExactText.tryCreate 256L "test.run"
             |> requireOk "tool name"
             |> NonBlankText.tryCreate
             |> requireOk "non-blank tool name")
            (digest "a")

    let policy = toolPolicy ()
    let contract = ToolContract.create contractKey policy
    let mutable reconciled = 0
    let mutable gapInvocations = 0

    let prepare input =
        let expected = firstText input

        Ok(fun request (_: CancellationToken) ->
            task {
                Expect.equal
                    (firstText (ToolInvocationRequest.input request))
                    expected
                    "preflight and invocation share the exact committed input"

                return
                    match expected with
                    | "completed" -> ToolInvocation.Completed(content "done", Some ResourceUsage.zero)
                    | "running" ->
                        ToolInvocation.ReturnedOpen(
                            content "started",
                            Some(content "handle-1"),
                            Some ResourceUsage.zero
                        )
                    | "recovery-gap" ->
                        ToolInvocation.ReturnedOpen(
                            content "started",
                            Some(content "handle-2"),
                            Some ResourceUsage.zero
                        )
                    | "refused" -> ToolInvocation.Refused(content "not started", Some ResourceUsage.zero)
                    | "uncertain" -> ToolInvocation.Uncertain(content "response lost", None)
                    | "authorized-gap" ->
                        gapInvocations <- gapInvocations + 1
                        ToolInvocation.Completed(content "must not be invoked", Some ResourceUsage.zero)
                    | other -> failtestf "unexpected fake input %s" other
            })

    let reconcile request (_: CancellationToken) =
        task {
            reconciled <- reconciled + 1

            let input =
                request |> ToolRecoveryRequest.attempt |> ActionAttempt.request |> firstText

            match input with
            | "running" ->
                Expect.equal
                    (ToolRecoveryRequest.runningHandle request)
                    (Some(content "handle-1"))
                    "recovery addresses the retained running handle"
            | "authorized-gap" ->
                Expect.isNone
                    (ToolRecoveryRequest.runningHandle request)
                    "an unobserved authorization has no fabricated handle"
            | other -> failtestf "unexpected recovery input %s" other

            return ToolReconciliation.ProvenStopped(content "handle exited", Some ResourceUsage.zero)
        }

    let adapter = ToolAdapter.create (digest "b") prepare reconcile

    let tool =
        ToolBinding.tryCreate contract adapter |> requireOk "trusted tool binding"

    AuthorityGate.setRestriction agent "test-authority" RestrictionDecision.Allowed (digest "c") (Instant 30L)
    |> requireOk "authority restriction"
    |> ignore

    let dispatcher =
        Dispatcher.acquire agent owner CancellationToken.None
        |> fun work -> work.GetAwaiter().GetResult()
        |> requireOk "dispatcher acquisition"

    let mutable instant = 40L

    let clock () =
        instant <- instant + 1L
        Instant instant

    let dispatch action =
        ToolDispatch.execute contentLimits clock dispatcher tool action CancellationToken.None
        |> fun work -> work.GetAwaiter().GetResult()
        |> requireOk "tool dispatch"

    let states = actions |> List.take 4 |> List.map dispatch
    let completed = ToolDispatchResult.state states[0]
    let running = ToolDispatchResult.state states[1]
    let refused = ToolDispatchResult.state states[2]
    let uncertain = ToolDispatchResult.state states[3]

    Expect.equal (ActionState.settlement completed) (Some EffectSettlement.ProvenStopped) "an immediate return settles"

    Expect.equal
        (ActionState.settlement running)
        (Some EffectSettlement.MayStillRun)
        "a returned-running action remains open"

    Expect.equal (ActionState.invocation refused) (Some InvocationOutcome.Refused) "a proven refusal is retained"

    Expect.equal
        (ActionState.invocation uncertain)
        (Some InvocationOutcome.Uncertain)
        "a lost response remains uncertain"

    let gapAuthorizedAt = clock ()

    AuthorityGate.authorizeAction contentLimits dispatcher actions[4] (ToolPolicy.attemptSpec gapAuthorizedAt policy)
    |> requireOk "crash-gap authorization"
    |> ignore

    let gap = dispatch actions[4]

    Expect.equal gapInvocations 0 "reopening an authorized attempt never repeats its invocation"

    Expect.isNone
        (gap |> ToolDispatchResult.state |> ActionState.invocation)
        "the missing observation remains explicit until recovery"

    dispatch actions[5] |> ignore

    let interruptedRecoveryAt = clock ()

    AuthorityGate.authorizeRecovery
        contentLimits
        dispatcher
        actions[5]
        (ToolPolicy.attemptSpec interruptedRecoveryAt policy)
        interruptedRecoveryAt
    |> requireOk "interrupted recovery authorization"
    |> ignore

    AuthorityGate.setRestriction agent "test-authority" RestrictionDecision.Revoked (digest "d") (clock ())
    |> requireOk "post-authorization revocation"
    |> ignore

    let reconciledState =
        ToolDispatch.recover contentLimits clock dispatcher tool actions[1] CancellationToken.None
        |> fun work -> work.GetAwaiter().GetResult()
        |> requireOk "tool recovery"
        |> ToolDispatchResult.state

    let recoveredGap =
        ToolDispatch.recover contentLimits clock dispatcher tool actions[4] CancellationToken.None
        |> fun work -> work.GetAwaiter().GetResult()
        |> requireOk "crash-gap recovery"
        |> ToolDispatchResult.state

    let exhaustedRecovery =
        ToolDispatch.recover contentLimits clock dispatcher tool actions[5] CancellationToken.None
        |> fun work -> work.GetAwaiter().GetResult()
        |> requireOk "interrupted final recovery"
        |> ToolDispatchResult.state

    Expect.equal reconciled 2 "recovery invokes the configured reconciler once per open action"

    Expect.equal
        (ActionState.settlement reconciledState)
        (Some EffectSettlement.ProvenStopped)
        "reconciliation settles the same action without repeating it"

    Expect.equal
        (ActionState.invocation recoveredGap)
        (Some InvocationOutcome.Uncertain)
        "recovery records the authorization gap as uncertain"

    Expect.equal
        (ActionState.settlement recoveredGap)
        (Some EffectSettlement.ProvenStopped)
        "recovery can settle the gap without rewriting its uncertain outcome"

    Expect.isTrue
        (ActionState.recoveryExhausted exhaustedRecovery)
        "an interrupted final recovery settles its resources and remains visibly exhausted"

    let resources = Resources.snapshot agent |> requireOk "settled action resources"

    for resource in resources do
        let baseline =
            baselineResources
            |> List.find (ResourceSnapshot.kind >> (=) (ResourceSnapshot.kind resource))

        Expect.equal
            (ResourceSnapshot.ordinaryReserved resource)
            (ResourceSnapshot.ordinaryReserved baseline)
            "completed action attempts release ordinary reservations"

        Expect.equal
            (ResourceSnapshot.recoveryReserved resource)
            (ResourceSnapshot.recoveryReserved baseline)
            "completed reconciliation attempts release recovery reservations"

    let consumed kind =
        resources
        |> List.find (ResourceSnapshot.kind >> (=) kind)
        |> ResourceSnapshot.consumed

    Expect.equal
        (consumed ResourceKind.Spend)
        300_000L
        "known zero usage settles exactly while unknown invocation and recovery gaps consume worst-case spend"

    Expect.equal (consumed ResourceKind.Retry) 3L "each reconciliation consumes one protected retry unit"

    Dispatcher.fence dispatcher
    |> fun work -> work.GetAwaiter().GetResult()
    |> requireOk "dispatcher fence"

let tests =
    testList
        "Galatea.Runtime.ToolTests"
        [ testList
              "e2e"
              [ testCase
                    "generic dispatch records exact outcomes and reconciles the same running action"
                    ``generic dispatch records exact outcomes and reconciles the same running action`` ] ]
