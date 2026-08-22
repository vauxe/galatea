namespace Galatea.App

open System
open System.Text.Json
open Galatea.Core
open Galatea.Runtime

type ToolRegistration =
    { name: string
      description: string
      inputSchema: string
      handler: CapabilityAdapter }

[<RequireQualifiedAccess>]
type ToolRegistryFailure =
    | InvalidLimit
    | LimitExceeded
    | InvalidPublication of ToolPublicationError
    | InvalidSchema of string
    | InvalidHandler
    | DuplicateName of string
    | DuplicateContract of ToolContractKey

type ToolRegistry =
    private
        { publicationsValue: ToolPublication list
          handlersValue: Map<ToolContractKey, CapabilityAdapter> }

module ToolRegistry =

    let private bindContract publication (handler: CapabilityAdapter) =
        let contract = ToolPublication.contract publication

        let replayPolicy =
            match handler.replayPolicy with
            | ReplayPolicy.Repeatable -> "repeatable"
            | ReplayPolicy.AtMostOnce -> "at-most-once"

        let fingerprint =
            CapabilityFingerprint.derive
                [ contract |> ToolContractKey.digest |> ContentDigest.toText
                  handler.fingerprint |> CapabilityFingerprint.digest |> ContentDigest.toText
                  replayPolicy
                  if handler.createsResultEvent then
                      "result-event"
                  else
                      "no-result-event" ]

        { handler with
            fingerprint = fingerprint }

    let private name publication =
        publication
        |> ToolPublication.contract
        |> ToolContractKey.name
        |> NonBlankText.text
        |> ExactText.value

    let private validSchema (value: string) =
        try
            use document = JsonDocument.Parse value

            if document.RootElement.ValueKind = JsonValueKind.Object then
                Ok()
            else
                Error "tool input schema must be a JSON object"
        with
        | :? JsonException
        | :? ArgumentException -> Error "tool input schema is not valid JSON"

    let tryCreate maximumEntries maximumDescriptionBytes maximumSchemaBytes registrations =
        if maximumEntries < 0 || maximumDescriptionBytes <= 0L || maximumSchemaBytes <= 0L then
            Error ToolRegistryFailure.InvalidLimit
        elif List.length registrations > maximumEntries then
            Error ToolRegistryFailure.LimitExceeded
        else
            let rec collect names contracts publications handlers =
                function
                | [] ->
                    Ok
                        { publicationsValue = publications |> List.sortBy name
                          handlersValue = handlers }
                | registration :: tail ->
                    match
                        ToolPublication.tryCreate
                            maximumDescriptionBytes
                            maximumSchemaBytes
                            registration.name
                            registration.description
                            registration.inputSchema,
                        validSchema registration.inputSchema
                    with
                    | Error error, _ -> Error(ToolRegistryFailure.InvalidPublication error)
                    | _, Error error -> Error(ToolRegistryFailure.InvalidSchema error)
                    | Ok publication, Ok() ->
                        let publicationName = name publication
                        let contract = ToolPublication.contract publication

                        if Set.contains publicationName names then
                            Error(ToolRegistryFailure.DuplicateName publicationName)
                        elif Set.contains contract contracts then
                            Error(ToolRegistryFailure.DuplicateContract contract)
                        elif
                            String.IsNullOrWhiteSpace registration.handler.adapter
                            || (EventSource.tryCreate registration.handler.adapter "operation" None
                                |> Result.isError)
                        then
                            Error ToolRegistryFailure.InvalidHandler
                        else
                            collect
                                (Set.add publicationName names)
                                (Set.add contract contracts)
                                (publication :: publications)
                                (Map.add contract (bindContract publication registration.handler) handlers)
                                tail

            collect Set.empty Set.empty [] Map.empty registrations

    let publications registry = registry.publicationsValue

    let resolve contract registry =
        Map.tryFind contract registry.handlersValue

    let permissions registry =
        registry.publicationsValue
        |> List.map (ToolPublication.contract >> Capability.Tool >> DecisionPermission.Call)
        |> fun permissions -> DecisionPermissions.tryCreate permissions.Length permissions
        |> Result.defaultWith (fun error -> invalidOp (sprintf "validated tool registry became invalid: %A" error))

    let capabilityFingerprints registry =
        registry.handlersValue
        |> Map.toList
        |> List.map (fun (contract, handler) -> Capability.Tool contract, handler.fingerprint)
        |> Map.ofList
