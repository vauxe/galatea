namespace Galatea.Core

[<Struct>]
type Problem = private Problem of AgentContent

module Problem =
    let create detail = Problem detail
    let detail (Problem detail) = detail

[<RequireQualifiedAccess>]
type DecisionOutcome =
    | Applied
    | Rejected of Problem
    | Stale

[<RequireQualifiedAccess>]
type CallOutcome<'output> =
    | Returned of 'output
    | Refused of Problem
    | Failed of Problem
    | RetryAt of Instant * Problem
    | Indeterminate of Problem

type ModelResponse =
    { decision: Decision
      evidence: AgentContent }

[<RequireQualifiedAccess>]
type RecordedOutput =
    | NoContent
    | Content of ContentDigest
    | NotStored of ContentDigest * Problem

[<RequireQualifiedAccess>]
type AttemptKind =
    | Execute
    | Reconcile

[<RequireQualifiedAccess>]
type ReplayPolicy =
    | Repeatable
    | AtMostOnce

[<Struct>]
type ExclusionKey = private ExclusionKey of NonBlankText

module ExclusionKey =
    let create value = ExclusionKey value
    let text (ExclusionKey value) = value
    let value = text >> NonBlankText.text >> ExactText.value

type AttemptContext =
    { operationId: OperationId
      attemptId: AttemptId
      kind: AttemptKind
      deadline: Instant }
