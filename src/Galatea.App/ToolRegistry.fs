namespace Galatea.App

open System.Threading.Tasks
open Galatea.Core

// A Tools registry: tools are data (name → schema + handler), added without touching the core. An unknown
// name is an honest Refused outcome, not an exception crossing into the loop.
module ToolRegistry =
    type Handler = Args -> Task<ToolOutcome>

    let create (handlers: Map<string, ToolDefinition * Handler>) : Tools =
        { catalog = fun () -> { tools = handlers |> Map.toList |> List.map (fun (_, (s, _)) -> s) }
          call =
            fun call ->
                let (ToolName name) = call.tool

                match Map.tryFind name handlers with
                | Some(_, h) -> h call.args
                | None -> Task.FromResult(Refused("no such tool: " + name)) }
