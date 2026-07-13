namespace Galatea.App

open System
open System.IO

// Owner-provisioned local process reach. `run` is explicit and unconfined until an OS sandbox exists; path-string
// filesystem tools are intentionally absent because they cannot enforce a capability boundary honestly.
module ExternalTools =

    // Cross the environment-dependent half of the configuration boundary exactly once. A disabled/unavailable intent
    // remains diagnostic data but cannot enter tool authority. The first enabled run wins because every run grant would
    // otherwise publish the same two public contracts.
    let resolve (projectDirectory: string) (toolAccess: ToolAccessConfig list) : ToolAccessResolution =
        let workingDirectory = Path.GetFullPath projectDirectory

        let rec loop runResolved capabilities diagnostics remaining =
            match remaining with
            | [] ->
                { capabilities = List.rev capabilities
                  diagnostics = List.rev diagnostics }
            | intent :: rest ->
                match intent with
                | Run grant when not grant.unconfined ->
                    loop
                        runResolved
                        capabilities
                        ("tool 'run' skipped — it cannot be confined in-process (no OS sandbox yet); set \"unconfined\": true to register it anyway, only on a machine where you accept arbitrary code execution that can reach the store"
                         :: diagnostics)
                        rest
                | Run _ when runResolved ->
                    loop
                        runResolved
                        capabilities
                        ("tool 'run' already provisioned — keeping the first enabled entry"
                         :: diagnostics)
                        rest
                | Run grant ->
                    let shellProgram, shellArgs =
                        Exec.resolveShell (grant.shell |> Option.defaultValue "") grant.shellArgs

                    let capability =
                        UnconfinedRun
                            { timeoutSec = grant.timeoutSec
                              shellProgram = shellProgram
                              shellArgs = shellArgs
                              workingDirectory = workingDirectory }

                    loop true (capability :: capabilities) diagnostics rest
                | Mcp grant ->
                    let capability =
                        McpCapability
                            { prefix = grant.prefix |> Option.defaultValue "mcp"
                              transport = grant.transport }

                    loop runResolved (capability :: capabilities) diagnostics rest
                | UnavailableFs ->
                    loop
                        runResolved
                        capabilities
                        ("tool kind 'fs' is unavailable without an enforcing boundary — skipped"
                         :: diagnostics)
                        rest

        loop false [] [] toolAccess

    // One owner grant publishes one process protocol. Both completed commands and yielded sessions use the same
    // pipe engine, so there is no second lifecycle hidden behind a convenience factory.
    let provision
        (host: ProcessSessions.Host)
        (resolution: ToolAccessResolution)
        : Map<string, ToolRegistry.Entry> * string list =
        let warnings = ResizeArray<string>(resolution.diagnostics)

        let entriesFor capability : (string * ToolRegistry.Entry) list =
            match capability with
            | UnconfinedRun grant ->
                let timeout = TimeSpan.FromSeconds grant.timeoutSec

                warnings.Add
                    "tool 'run' registered UNCONFINED (you opted in) — it has no filesystem restriction; a command it runs has this process's full privileges and can reach the store"

                ProcessSessions.entries host grant.shellProgram grant.shellArgs grant.workingDirectory timeout
            | McpCapability _ -> []

        let entries =
            (Map.empty, resolution.capabilities |> List.collect entriesFor)
            ||> List.fold (fun accumulated (name, value) ->
                if Map.containsKey name accumulated then
                    warnings.Add(sprintf "tool '%s' already provisioned — keeping the first" name)
                    accumulated
                else
                    Map.add name value accumulated)

        entries, List.ofSeq warnings
