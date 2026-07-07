namespace Galatea.App

open System.Threading.Tasks
open Galatea.Core

// A Tools registry: tools are data (name → schema + handler), added without touching the core. An unknown
// name is an honest Refused outcome, not an exception crossing into the loop.
module ToolRegistry =
    type Handler = Args -> Task<ToolOutcome>

    // Build a Tools registry. `deferred` names are kept OUT of the always-rendered catalog (so the long tail of
    // mounted MCP schemas need not tax every frame) yet stay fully callable by exact name and discoverable via
    // `find_tool` — the token-economy the design forces. deferred = ∅ → everything resident.
    let createDeferring (deferred: Set<string>) (handlers: Map<string, ToolDefinition * Handler>) : Tools =
        { catalog =
            fun () ->
                { tools =
                    handlers
                    |> Map.toList
                    |> List.choose (fun (n, (s, _)) -> if Set.contains n deferred then None else Some s) }
          call =
            fun call ->
                let (ToolName name) = call.tool

                match Map.tryFind name handlers with
                | Some(_, h) -> h call.args
                | None -> Task.FromResult(Refused("no such tool: " + name)) }

    let create (handlers: Map<string, ToolDefinition * Handler>) : Tools = createDeferring Set.empty handlers
