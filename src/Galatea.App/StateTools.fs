namespace Galatea.App

open System
open System.Globalization
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

[<RequireQualifiedAccess>]
type StateToolsFailure = ResultCapacityTooSmall

module StateTools =

    [<Literal>]
    let authority = "galatea.state"

    open ReminderTools
    open StateReadTools

    let private binding implementation =
        ActionBinding.tryCreate "galatea-state" implementation authority "selected-agent-store"
        |> Result.defaultWith (fun failure -> invalidOp (sprintf "could not construct state-tool binding: %A" failure))

    let private reminderGrant attemptLimits resources reservation implementation =
        let conflicts =
            ConflictScope.tryKnown 1 [ "agent-reminders" ]
            |> Result.defaultWith (fun failure ->
                invalidOp (sprintf "could not construct reminder conflict scope: %A" failure))

        { binding = binding implementation
          limits = attemptLimits
          resources = resources
          reservation = reservation
          notificationRule = None
          safety =
            { effect = Some ActionEffectKind.Mutating
              repeatability = Some Repeatability.unsafeToRepeat
              conflicts = Some conflicts
              recovery = Some RecoveryRule.ReconcileOnly } }

    let private readGrant attemptLimits resources reservation implementation =
        let repeatability =
            Repeatability.tryProvenSafe "the adapter only reads one immutable SQLite snapshot"
            |> Result.defaultWith (fun failure ->
                invalidOp (sprintf "could not construct state-read repeatability: %A" failure))

        let conflicts =
            ConflictScope.tryKnown 0 []
            |> Result.defaultWith (fun failure ->
                invalidOp (sprintf "could not construct state-read conflict scope: %A" failure))

        { binding = binding implementation
          limits = attemptLimits
          resources = resources
          reservation = reservation
          notificationRule = None
          safety =
            { effect = Some ActionEffectKind.ReadOnly
              repeatability = Some repeatability
              conflicts = Some conflicts
              recovery = Some RecoveryRule.ReconcileOrRepeat } }

    let create
        reminderLimits
        stateLimits
        statusLimits
        recallLimits
        offeredTools
        agent
        dispatcher
        clock
        attemptLimits
        resources
        reservation
        =
        let contentLimits = ReminderLimits.content reminderLimits

        let maximum =
            min contentLimits.maxInlineUtf8Bytes (ActionAttemptLimits.maximumResultBytes attemptLimits)

        if maximum < 256L then
            Error StateToolsFailure.ResultCapacityTooSmall
        else
            let remindSchema =
                """{"type":"object","additionalProperties":false,"required":["content","schedule"],"properties":{"content":{"type":"string"},"schedule":{"oneOf":[{"type":"object","additionalProperties":false,"required":["kind","at"],"properties":{"kind":{"const":"absolute"},"at":{"type":"integer"}}},{"type":"object","additionalProperties":false,"required":["kind","after_ms"],"properties":{"kind":{"const":"relative"},"after_ms":{"type":"integer","minimum":0}}},{"type":"object","additionalProperties":false,"required":["kind","every_ms"],"properties":{"kind":{"const":"elapsed"},"every_ms":{"type":"integer","minimum":1}}},{"type":"object","additionalProperties":false,"required":["kind","first_local","time_zone","months","days","skipped","repeated"],"properties":{"kind":{"const":"calendar"},"first_local":{"type":"string"},"time_zone":{"type":"string"},"months":{"type":"integer","minimum":0},"days":{"type":"integer","minimum":0},"skipped":{"enum":["offset_before","offset_after"]},"repeated":{"enum":["earlier","later"]}}}]}}}"""

            let cancelSchema =
                """{"type":"object","additionalProperties":false,"required":["reminder_id"],"properties":{"reminder_id":{"type":"string"}}}"""

            let statusSchema = """{"type":"object","additionalProperties":false}"""

            let recallSchema =
                """{"type":"object","additionalProperties":false,"properties":{"scope":{"enum":["history","memory","content"]},"text":{"type":"string"},"source":{"type":"string"},"kind":{"type":"string"},"identity":{"type":"string"},"from":{"type":"integer"},"until":{"type":"integer"},"continuation":{"type":"string"},"page_size":{"type":"integer","minimum":1}}}"""

            let allOfferedTools =
                [ "cancel_reminder"; "recall"; "remind"; "status" ] @ offeredTools
                |> List.distinct
                |> List.sort

            Ok
                [ { discovery =
                      { name = "status"
                        description =
                          "Inspect bounded current state, active and blocked work, recovery state, reminders, offered tools, and finite resource headroom."
                        inputSchema = statusSchema
                        adapter =
                          statusAdapter maximum contentLimits stateLimits statusLimits allOfferedTools clock agent }
                    grant = readGrant attemptLimits resources reservation statusImplementation
                    availability = ToolAvailability.Published }
                  { discovery =
                      { name = "recall"
                        description =
                          "Search retained history, memory, and content by source, kind, identity, text, or time with an exclusive continuation cursor."
                        inputSchema = recallSchema
                        adapter = recallAdapter maximum contentLimits recallLimits stateLimits agent }
                    grant = readGrant attemptLimits resources reservation recallImplementation
                    availability = ToolAvailability.Published }
                  { discovery =
                      { name = "remind"
                        description =
                          "Create durable text for this thread. Use absolute or relative one-time time, elapsed recurrence, or a calendar recurrence with explicit time-zone disambiguation."
                        inputSchema = remindSchema
                        adapter = remindAdapter reminderLimits maximum contentLimits dispatcher clock }
                    grant = reminderGrant attemptLimits resources reservation reminderImplementation
                    availability = ToolAvailability.Published }
                  { discovery =
                      { name = "cancel_reminder"
                        description =
                          "Cancel undelivered future occurrences of a durable reminder. Accepted reminder inputs remain."
                        inputSchema = cancelSchema
                        adapter = cancellationAdapter reminderLimits maximum contentLimits dispatcher clock }
                    grant = reminderGrant attemptLimits resources reservation cancellationImplementation
                    availability = ToolAvailability.Published } ]
