namespace Galatea.App

open System
open System.Text.Json
open Galatea.Core
open Galatea.Runtime

type ToolRegistration =
    { name: string
      description: string
      inputSchema: string
      handler: EffectHandler }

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
          handlersValue: Map<ToolContractKey, EffectHandler> }

module ToolRegistry =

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
                                (Map.add contract registration.handler handlers)
                                tail

            collect Set.empty Set.empty [] Map.empty registrations

    let publications registry = registry.publicationsValue

    let resolve contract registry =
        Map.tryFind contract registry.handlersValue

    let capabilities registry =
        registry.publicationsValue
        |> List.map (ToolPublication.contract >> EffectCapability.Tool)
        |> fun capabilities -> EffectCapabilities.tryCreate capabilities.Length capabilities
        |> Result.defaultWith (fun error -> invalidOp (sprintf "validated tool registry became invalid: %A" error))
