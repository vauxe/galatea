module Galatea.App.ToolRegistryTests

open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.App
open Galatea.Core
open Galatea.Runtime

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

let private digest value =
    ContentDigest.tryParse (String.replicate 64 value) |> requireOk "content digest"

let private adapter =
    ToolAdapter.create
        (digest "b")
        (fun _ ->
            Ok(fun _ (_: CancellationToken) ->
                Task.FromResult(
                    ToolInvocation.Refused(
                        [ AgentContent.Text(ExactText.tryCreate 32L "unused" |> requireOk "text") ]
                        |> StateContent.tryCreate
                            { maxParts = 1
                              maxInlineUtf8Bytes = 32L
                              maxReferencedBytes = 0L
                              maxPreviewUtf8Bytes = 0L }
                        |> requireOk "content",
                        Some ResourceUsage.zero
                    )
                )))
        (fun _ _ -> Task.FromResult(ToolReconciliation.StillUnknown(None, Some ResourceUsage.zero)))

let private grant safety =
    let binding =
        ActionBinding.tryCreate "configured-adapter" (digest "b") "search-authority" "search-account"
        |> requireOk "action binding"

    let limits =
        ActionAttemptLimits.tryCreate 4096L 4096L 2L 2L |> requireOk "attempt limits"

    let reservation =
        ActionReservation.tryCreate 65_536L 16_384L 16_384L |> requireOk "reservation"

    { binding = binding
      limits = limits
      resources = actionResourceLimits
      reservation = reservation
      notificationRule = None
      safety = safety }

let ``discovery supplies presentation while host grants all safety properties`` () =
    let publicationLimits =
        ToolPublicationLimits.tryCreate 256L 4096L |> requireOk "publication limits"

    let discovery: DiscoveredTool =
        { name = "search"
          description = "Search the configured corpus."
          inputSchema = "{\"type\":\"object\"}"
          adapter = adapter }

    let recoveryDiscovery: DiscoveredTool =
        { discovery with
            name = "retired-search"
            description = "Recover calls made through the retired search contract." }

    let conservative: ToolSafetyClaims =
        { effect = None
          repeatability = None
          conflicts = None
          recovery = None }

    let registry =
        ToolRegistry.tryCreate
            publicationLimits
            4
            [ { discovery = discovery
                grant = grant conservative
                availability = ToolAvailability.Published }
              { discovery = recoveryDiscovery
                grant = grant conservative
                availability = ToolAvailability.RecoveryOnly } ]
        |> requireOk "target tool registry"

    let publication = ToolRegistry.publications registry |> List.exactlyOne
    let contractKey = ToolPublication.contract publication

    let policy =
        ToolRegistry.resolve contractKey registry
        |> Option.defaultWith (fun () -> failtest "published contract has no trusted binding")
        |> ToolBinding.contract
        |> ToolContract.policy

    Expect.equal (ToolPolicy.effect policy) ActionEffectKind.Mutating "missing effect information is mutating"

    Expect.equal
        (Repeatability.kind (ToolPolicy.repeatability policy))
        RepeatabilityKind.Unsafe
        "discovery cannot claim repeat safety"

    Expect.isTrue (ConflictScope.isBroad (ToolPolicy.conflicts policy)) "discovery cannot narrow conflicts"

    Expect.equal (ToolPolicy.recovery policy) RecoveryRule.ReconcileOnly "discovery cannot grant invocation retry"

    let capabilities = ToolRegistry.capabilities registry |> ActionCapabilities.values

    Expect.equal capabilities [ ActionCapability.Tool contractKey ] "only the configured publication is offered"

    let recoveryContract =
        ToolPublication.tryCreate
            publicationLimits
            recoveryDiscovery.name
            recoveryDiscovery.description
            recoveryDiscovery.inputSchema
        |> requireOk "recovery-only publication"
        |> ToolPublication.contract

    Expect.isSome
        (ToolRegistry.resolve recoveryContract registry)
        "a recovery-only binding stays resolvable without becoming a capability"

let tests =
    testList
        "Galatea.App.ToolRegistryTests"
        [ testList
              "unit"
              [ testCase
                    "discovery supplies presentation while host grants all safety properties"
                    ``discovery supplies presentation while host grants all safety properties`` ] ]
