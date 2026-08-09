namespace Galatea.App

open System
open System.Text.Json
open Galatea.Core
open Galatea.Runtime

type ToolSafetyClaims =
    { effect: ActionEffectKind option
      repeatability: Repeatability option
      conflicts: ConflictScope option
      recovery: RecoveryRule option }

type ToolGrant =
    { binding: ActionBinding
      limits: ActionAttemptLimits
      resources: ActionResourceLimits
      reservation: ActionReservation
      notificationRule: StateContent option
      safety: ToolSafetyClaims }

type DiscoveredTool =
    { name: string
      description: string
      inputSchema: string
      adapter: ToolAdapter }

[<RequireQualifiedAccess>]
type ToolAvailability =
    | Published
    | RecoveryOnly

type ToolRegistration =
    { discovery: DiscoveredTool
      grant: ToolGrant
      availability: ToolAvailability }

[<RequireQualifiedAccess>]
type ToolRegistryFailure =
    | InvalidLimit
    | LimitExceeded
    | InvalidPublication of ToolPublicationError
    | InvalidSchema
    | InvalidPolicy of ToolPolicyError
    | ImplementationMismatch
    | DuplicateName of string
    | DuplicateContract of ToolContractKey

type ToolRegistry =
    private
        { publicationsValue: ToolPublication list
          bindingsValue: Map<ToolContractKey, ToolBinding>
          maximumEntriesValue: int }

module ToolRegistry =

    let private validSchema (value: string) =
        try
            use document = JsonDocument.Parse value
            document.RootElement.ValueKind = JsonValueKind.Object
        with
        | :? JsonException
        | :? ArgumentException -> false

    let private publicName publication =
        publication
        |> ToolPublication.contract
        |> ToolContractKey.name
        |> NonBlankText.text
        |> ExactText.value

    let tryCreate publicationLimits maximumEntries registrations =
        if maximumEntries < 0 then
            Error ToolRegistryFailure.InvalidLimit
        elif List.length registrations > maximumEntries then
            Error ToolRegistryFailure.LimitExceeded
        else
            let rec collect names contracts publications bindings =
                function
                | [] ->
                    let ordered =
                        publications
                        |> List.sortBy (fun publication ->
                            let contract = ToolPublication.contract publication

                            publicName publication, (contract |> ToolContractKey.digest |> ContentDigest.toText))

                    Ok
                        { publicationsValue = ordered
                          bindingsValue = bindings
                          maximumEntriesValue = maximumEntries }
                | registration :: tail ->
                    let discovered = registration.discovery

                    match
                        ToolPublication.tryCreate
                            publicationLimits
                            discovered.name
                            discovered.description
                            discovered.inputSchema
                    with
                    | Error failure -> Error(ToolRegistryFailure.InvalidPublication failure)
                    | Ok publication when not (validSchema discovered.inputSchema) ->
                        Error ToolRegistryFailure.InvalidSchema
                    | Ok publication ->
                        let name = publicName publication
                        let contractKey = ToolPublication.contract publication

                        if Set.contains contractKey contracts then
                            Error(ToolRegistryFailure.DuplicateContract contractKey)
                        elif
                            registration.availability = ToolAvailability.Published
                            && Set.contains name names
                        then
                            Error(ToolRegistryFailure.DuplicateName name)
                        else
                            let safety = registration.grant.safety
                            let effect = safety.effect |> Option.defaultValue ActionEffectKind.Mutating

                            let repeatability =
                                safety.repeatability |> Option.defaultValue Repeatability.unsafeToRepeat

                            let conflicts = safety.conflicts |> Option.defaultValue ConflictScope.broad

                            let recovery = safety.recovery |> Option.defaultValue RecoveryRule.ReconcileOnly

                            match
                                ToolPolicy.tryCreate
                                    effect
                                    registration.grant.binding
                                    repeatability
                                    conflicts
                                    recovery
                                    registration.grant.limits
                                    registration.grant.resources
                                    registration.grant.reservation
                                    registration.grant.notificationRule
                            with
                            | Error failure -> Error(ToolRegistryFailure.InvalidPolicy failure)
                            | Ok policy ->
                                let contract = ToolContract.create (ToolPublication.contract publication) policy

                                match ToolBinding.tryCreate contract discovered.adapter with
                                | Error ToolBindingError.ImplementationMismatch ->
                                    Error ToolRegistryFailure.ImplementationMismatch
                                | Ok binding ->
                                    let nextNames, nextPublications =
                                        match registration.availability with
                                        | ToolAvailability.Published -> Set.add name names, publication :: publications
                                        | ToolAvailability.RecoveryOnly -> names, publications

                                    collect
                                        nextNames
                                        (Set.add contractKey contracts)
                                        nextPublications
                                        (Map.add contractKey binding bindings)
                                        tail

            collect Set.empty Set.empty [] Map.empty registrations

    let publications registry = registry.publicationsValue

    let resolve contract registry =
        Map.tryFind contract registry.bindingsValue

    let authorities registry =
        registry.bindingsValue
        |> Map.values
        |> Seq.map (
            ToolBinding.contract
            >> ToolContract.policy
            >> ToolPolicy.binding
            >> ActionBinding.authority
        )
        |> Seq.distinct
        |> Seq.sortWith (fun left right -> StringComparer.Ordinal.Compare(left, right))
        |> Seq.toList

    let capabilities registry =
        registry.publicationsValue
        |> List.map (ToolPublication.contract >> ActionCapability.Tool)
        |> ActionCapabilities.tryCreate registry.maximumEntriesValue
        |> Result.defaultWith (fun failure ->
            invalidOp (sprintf "validated tool registry has invalid capabilities: %A" failure))
