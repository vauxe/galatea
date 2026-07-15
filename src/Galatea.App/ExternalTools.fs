namespace Galatea.App

open System
open System.IO

// Owner-provisioned local process reach. `run` is explicit and unconfined until an OS sandbox exists; path-string
// filesystem tools are intentionally absent because they cannot enforce a capability boundary honestly.
module ExternalTools =

    // Cross the environment-dependent half of the configuration boundary exactly once. Config has already rejected
    // ambiguous grants, including more than one run entry.
    let resolve (projectDirectory: string) (toolAccess: ToolAccessConfig list) : EffectiveToolCapability list =
        let workingDirectory = Path.GetFullPath projectDirectory

        let resolveOne =
            function
            | Run grant ->
                let shellProgram, shellArgs =
                    Exec.resolveShell (grant.shell |> Option.defaultValue "") grant.shellArgs

                UnconfinedRun
                    { timeoutSec = grant.timeoutSec
                      shellProgram = shellProgram
                      shellArgs = shellArgs
                      workingDirectory = workingDirectory }
            | Mcp grant ->
                McpCapability
                    { prefix = grant.prefix |> Option.defaultValue "mcp"
                      transport = grant.transport }

        List.map resolveOne toolAccess

    // One owner grant publishes one process protocol. Both completed commands and yielded sessions use the same
    // pipe engine, so there is no second lifecycle hidden behind a convenience factory.
    let provision
        (host: ProcessSessions.Host)
        (capabilities: EffectiveToolCapability list)
        : Map<string, ToolRegistry.Entry> * string list =
        let warnings = ResizeArray<string>()

        let entriesFor capability : (string * ToolRegistry.Entry) list =
            match capability with
            | UnconfinedRun grant ->
                let timeout = TimeSpan.FromSeconds grant.timeoutSec

                warnings.Add
                    "tool 'run' registered UNCONFINED (you opted in) — it has no filesystem restriction; a command it runs has this process's full privileges and can reach the store"

                ProcessSessions.entries host grant.shellProgram grant.shellArgs grant.workingDirectory timeout
            | McpCapability _ -> []

        let entries = capabilities |> List.collect entriesFor |> Map.ofList

        entries, List.ofSeq warnings

    let mergeUnique
        (existing: Map<string, ToolRegistry.Entry>)
        (discovered: (string * ToolRegistry.Entry) list)
        : Result<Map<string, ToolRegistry.Entry>, string> =
        let rec merge entries =
            function
            | [] -> Ok entries
            | (name, _) :: _ when Map.containsKey name entries -> Error name
            | (name, entry) :: rest -> merge (Map.add name entry entries) rest

        merge existing discovered
