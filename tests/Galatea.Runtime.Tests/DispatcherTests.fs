module Galatea.Runtime.DispatcherTests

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

let private awaitTask (work: Task<'value>) =
    work |> Async.AwaitTask |> Async.RunSynchronously

let private owner value =
    DispatcherOwner.tryCreate value |> requireOk "dispatcher owner"

let private acquire agent value =
    Dispatcher.acquire agent (owner value) CancellationToken.None
    |> awaitTask
    |> requireOk "dispatcher acquisition"

let private fence dispatcher =
    Dispatcher.fence dispatcher |> awaitTask |> requireOk "dispatcher fence"

let private allow agent decision revision at =
    AuthorityGate.setRestriction agent "test-authority" decision (digest revision) at
    |> requireOk "restriction update"

let ``replacement waits for active send and the fenced dispatcher stays stale`` () =
    let agent, firstAction, secondAction = createToolActions ()
    allow agent RestrictionDecision.Allowed "c" (Instant 30L) |> ignore
    let first = acquire agent "dispatcher-one"

    let scope = ConflictScope.tryKnown 4 [ "resource:a" ] |> requireOk "conflict scope"

    let attempt =
        AuthorityGate.authorizeAction contentLimits first firstAction (attemptSpec scope None)
        |> requireOk "fenced action authorization"
        |> ActionAttemptRecord.attempt

    let send =
        Dispatcher.beginSend first (ActionAttempt.authorization attempt)
        |> requireOk "first send lease"

    let fencing = Dispatcher.fence first

    Expect.isTrue
        (SpinWait.SpinUntil(
            (fun () -> Dispatcher.status first = DispatcherLeaseStatus.Fencing),
            TimeSpan.FromSeconds 2.0
        ))
        "fencing becomes visible before waiting for the active send"

    let replacement =
        Dispatcher.acquire agent (owner "dispatcher-two") CancellationToken.None

    let early =
        Task.WhenAny(replacement :> Task, Task.Delay(TimeSpan.FromMilliseconds 100.0))
        |> awaitTask

    Expect.notEqual early (replacement :> Task) "replacement cannot overtake an active send lease"

    send.Dispose()
    fencing |> awaitTask |> requireOk "first dispatcher fence"
    let second = replacement |> awaitTask |> requireOk "replacement dispatcher"

    Expect.isError
        (Dispatcher.beginSend first (ActionAttempt.authorization attempt))
        "a fenced dispatcher cannot begin another physical send"

    Expect.isError
        (AuthorityGate.authorizeAction contentLimits first secondAction (attemptSpec scope None))
        "a fenced dispatcher cannot authorize new work"

    Expect.isError
        (Dispatcher.beginSend second (ActionAttempt.authorization attempt))
        "a replacement cannot send the former dispatcher's attempt"

    let uncertain =
        InvocationObservation.tryCreate
            InvocationOutcome.Uncertain
            EffectSettlement.MayStillRun
            (content "the old send completed without a definite response")
            None
        |> requireOk "stale completion observation"

    Operations.recordInvocation contentLimits agent attempt uncertain None (Instant 31L)
    |> requireOk "stale authorized completion"
    |> ignore

    let current = Dispatcher.readCurrent agent |> requireOk "current dispatcher"

    Expect.equal
        (DispatcherSnapshot.owner current)
        (Some(owner "dispatcher-two"))
        "a late result for authorized work cannot restore stale ownership"

    fence second

let ``restriction updates order before and after the authorization boundary`` () =
    let agent, beforeAction, afterAction = createToolActions ()
    let dispatcher = acquire agent "restriction-race"
    let scope = ConflictScope.broad
    allow agent RestrictionDecision.Allowed "d" (Instant 40L) |> ignore
    allow agent RestrictionDecision.Revoked "e" (Instant 41L) |> ignore

    Expect.isError
        (AuthorityGate.authorizeAction contentLimits dispatcher beforeAction (attemptSpec scope None))
        "revocation committed before authorization blocks the attempt"

    allow agent RestrictionDecision.Allowed "f" (Instant 42L) |> ignore

    let authorized =
        AuthorityGate.authorizeAction contentLimits dispatcher beforeAction (attemptSpec scope None)
        |> requireOk "authorization before revocation"
        |> ActionAttemptRecord.attempt

    allow agent RestrictionDecision.Revoked "1" (Instant 43L) |> ignore

    let send =
        Dispatcher.beginSend dispatcher (ActionAttempt.authorization authorized)
        |> requireOk "already authorized send"

    Expect.isError
        (AuthorityGate.authorizeAction contentLimits dispatcher afterAction (attemptSpec scope None))
        "revocation after one authorization blocks only later attempts"

    send.Dispose()
    fence dispatcher

let tests =
    testList
        "Galatea.Runtime.DispatcherTests"
        [ testList
              "integration"
              [ testCase
                    "replacement waits for active send and the fenced dispatcher stays stale"
                    ``replacement waits for active send and the fenced dispatcher stays stale``
                testCase
                    "restriction updates order before and after the authorization boundary"
                    ``restriction updates order before and after the authorization boundary`` ] ]
