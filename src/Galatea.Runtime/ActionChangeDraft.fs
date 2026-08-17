namespace Galatea.Runtime

open Galatea.Core

type internal ActionChangeDraft =
    { identity: string
      kind: string
      outcome: InvocationOutcome option
      settlement: EffectSettlement option
      content: StateContent
      runningHandle: StateContent option
      resourceSettlement: ResourceSettlement option
      publishEvent: bool
      markDelivered: bool
      recordedAt: Instant }
