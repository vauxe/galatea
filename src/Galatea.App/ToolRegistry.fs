namespace Galatea.App

open System
open System.Security.Cryptography
open System.Text
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

module ToolRegistry =
    type Handler = ToolArgs -> Task<ToolOutcome>

    let private implementationDigest authorityRevision name contract (handler: Handler) =
        let moduleId =
            Reflection.Assembly.GetExecutingAssembly().ManifestModule.ModuleVersionId.ToString "N"

        let handlerType = handler.GetType().FullName
        let (Digest contractDigest) = contract.contractDigest
        let (AuthorityRevision authority) = authorityRevision

        let material =
            Canonical.fields [ moduleId; handlerType; name; contractDigest; authority ]

        SHA256.HashData(Encoding.UTF8.GetBytes material)
        |> Array.map (fun value -> value.ToString "x2")
        |> String.concat ""
        |> Digest

    let createWithAuthority
        (authorityRevision: AuthorityRevision)
        (handlers: Map<string, ToolDefinition * Handler>)
        : ToolRuntime =
        let publicCatalog =
            handlers
            |> Map.toList
            |> List.map (fun (_, (definition, _)) -> definition)
            |> ToolCatalog.create

        let implementationBindings =
            handlers
            |> Map.toList
            |> List.map (fun (name, (definition, handler)) ->
                definition.contract, implementationDigest authorityRevision name definition.contract handler)

        let (CatalogRevision publicRevision) = publicCatalog.revision

        let activationMaterial =
            publicRevision
            :: (implementationBindings
                |> List.map (fun (contract, Digest implementation) ->
                    let (Digest contractDigest) = contract.contractDigest
                    Canonical.fields [ contractDigest; implementation ]))
            |> Canonical.fields

        let catalog =
            { publicCatalog with
                revision =
                    CatalogRevision(
                        SHA256.HashData(Encoding.UTF8.GetBytes activationMaterial)
                        |> Array.map (fun value -> value.ToString "x2")
                        |> String.concat ""
                    ) }

        let resolve contract =
            let (ToolName name) = contract.name

            match Map.tryFind name handlers with
            | Some(definition, handler) when definition.contract = contract ->
                Some
                    { contract = contract
                      implementationDigest = implementationDigest authorityRevision name contract handler
                      invoke = handler }
            | _ -> None

        { catalog = fun () -> catalog
          resolve = resolve
          reconcile = fun _ -> Task.FromResult None }

    let create handlers =
        createWithAuthority (AuthorityRevision "unbound") handlers

    let bindings (tools: ToolRuntime) : (ToolContractRef * Digest) list =
        (tools.catalog ()).tools
        |> List.map (fun definition ->
            match tools.resolve definition.contract with
            | Some binding -> definition.contract, binding.implementationDigest
            | None -> failwith "an activated catalog tool has no implementation binding")
