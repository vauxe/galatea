namespace Galatea.App

open System.Text
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

module ToolRegistry =
    type Handler = ToolArgs -> Task<ToolOutcome>

    type Entry =
        { definition: ToolDefinition
          binding: ToolBinding }

    let private implementationDigest mode implementationId contract =
        let (Digest contractDigest) = contract.contractDigest

        let material =
            Canonical.fields [ "tool-implementation"; mode; implementationId; contractDigest ]

        Digest(Format.sha256Hex (Encoding.UTF8.GetBytes material))

    let immediate implementationId definition handler =
        { definition = definition
          binding =
            Immediate
                { contract = definition.contract
                  implementationDigest = implementationDigest "immediate" implementationId definition.contract
                  invoke = handler } }

    let effectfulWith implementationId definition preflight reconcile =
        { definition = definition
          binding =
            Effectful
                { contract = definition.contract
                  implementationDigest = implementationDigest "effectful" implementationId definition.contract
                  preflight = preflight
                  reconcile = reconcile } }

    let createWithAuthority (authorityRevision: AuthorityRevision) (entries: Map<string, Entry>) : ToolRuntime =
        for KeyValue(publicName, entry) in entries do
            let (ToolName declaredName) = entry.definition.tool

            if publicName <> declaredName then
                invalidArg
                    "entries"
                    (sprintf "tool registry key '%s' does not match declared public name '%s'" publicName declaredName)

            if ToolBinding.contract entry.binding <> entry.definition.contract then
                invalidArg "entries" (sprintf "tool '%s' binding does not match its published contract" declaredName)

            match entry.definition.schema with
            | None -> ()
            | Some schema ->
                match MachineJson.parseObject (sprintf "tool schema for '%s'" declaredName) schema with
                | Ok _ -> ()
                | Error reason -> invalidArg "entries" reason

        let publicCatalog =
            entries
            |> Map.toList
            |> List.map (fun (_, entry) -> entry.definition)
            |> ToolCatalog.create

        let bindings =
            entries
            |> Map.toList
            |> List.map (fun (_, entry) -> entry.definition.contract, entry.binding)
            |> Map.ofList

        let (CatalogRevision publicRevision) = publicCatalog.revision
        let (AuthorityRevision authority) = authorityRevision

        let activationMaterial =
            [ "tool-binding-set"; authority; publicRevision ]
            @ (bindings
               |> Map.toList
               |> List.map (fun (contract, binding) ->
                   let (Digest contractDigest) = contract.contractDigest
                   let (Digest implementation) = ToolBinding.implementationDigest binding
                   Canonical.fields [ contractDigest; implementation ]))
            |> Canonical.fields

        let activation =
            { catalogRevision = publicCatalog.revision
              authorityRevision = authorityRevision
              bindingSetDigest = Digest(Format.sha256Hex (Encoding.UTF8.GetBytes activationMaterial)) }

        { catalog = publicCatalog
          activation = activation
          bindings = bindings }

    let create handlers =
        createWithAuthority (AuthorityRevision "unbound") handlers

    let bindings (tools: ToolRuntime) : (ToolContractRef * Digest) list =
        tools.catalog.tools
        |> List.map (fun definition ->
            match ToolRuntime.resolve definition.contract tools with
            | Some binding -> definition.contract, ToolBinding.implementationDigest binding
            | None -> failwith "an activated catalog tool has no implementation binding")
