namespace Galatea.App.Tools

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Galatea.Agent
open Galatea.App.Common

/// Explicit inputs for the host's tool adapters.
type ToolSetOptions =
    {
        /// `None` omits the `shell` tool.
        shell: ShellBackend option
        /// The `read` adapter with the host's image support.
        fileRead: ToolAdapter
        prepareImage: byte array -> Result<string * byte array, string>
        mcp: McpMountOptions list
        /// Directories whose subdirectories hold `SKILL.md` files.
        skillDirectories: string list
        /// The directory holding installed plugins, and the selected plugin names.
        pluginsDirectory: string
        plugins: string list
    }

/// The host's tool adapters and the owner of their live resources (MCP connections).
type ToolSet =
    {
        tools: ToolAdapter list
        /// Optional MCP servers that did not start, and skipped Skills or plugin components.
        notices: string list
        close: unit -> Task
    }

    interface IAsyncDisposable with
        member this.DisposeAsync() = ValueTask(this.close ())

module ToolSet =
    let private closeAll (mounts: McpToolAdapters.Mount list) =
        fun () ->
            task {
                let! failures =
                    mounts
                    |> List.mapi (fun index mount -> $"MCP mount %d{index}", mount.close)
                    |> ResourceCleanup.close ResourceCleanup.timeout

                if not failures.IsEmpty then
                    raise (IOException(String.concat "\n" failures))
            }
            :> Task

    let private mountAll prepareImage (options: McpMountOptions list) (cancellation: CancellationToken) =
        let rec collect mounted notices remaining =
            task {
                match remaining with
                | [] -> return Ok(List.rev mounted, List.rev notices)
                | (mount: McpMountOptions) :: rest ->
                    let! result =
                        task {
                            try
                                return! McpToolAdapters.mount prepareImage mount cancellation
                            with :? OperationCanceledException as failure ->
                                // Release the servers already mounted, then stop.
                                do! closeAll mounted ()
                                return raise failure
                        }

                    match result with
                    | Ok value -> return! collect (value :: mounted) notices rest
                    | Error reason when mount.required ->
                        do! closeAll mounted ()
                        return Error $"Required MCP %s{mount.prefix}: %s{reason}"
                    | Error reason -> return! collect mounted ($"MCP %s{mount.prefix}: %s{reason}" :: notices) rest
            }

        collect [] [] options

    /// Builds `read`, `edit`, `write`, and optionally `shell`, `skill`, and MCP tools.
    /// A required MCP server that fails, or an invalid plugin or Skills directory, is an `Error`.
    let create (options: ToolSetOptions) (cancellation: CancellationToken) : Task<Result<ToolSet, string>> =
        task {
            let shell = options.shell |> Option.map ShellTool.create |> Option.toList

            match SkillTool.create options.skillDirectories options.pluginsDirectory options.plugins with
            | Error reason -> return Error reason
            | Ok(skill, skillNotices) ->
                let! mounted = mountAll options.prepareImage options.mcp cancellation

                match mounted with
                | Error reason -> return Error reason
                | Ok(mounts, mcpNotices) ->
                    let tools =
                        [ options.fileRead; FileTools.edit; FileTools.write ]
                        @ shell
                        @ Option.toList skill
                        @ (mounts |> List.collect _.tools)

                    match tools |> List.countBy _.spec.name |> List.tryFind (fun (_, count) -> count > 1) with
                    | Some(name, _) ->
                        do! closeAll mounts ()
                        return Error $"Two tools are named %s{name}."
                    | None ->
                        return
                            Ok
                                { tools = tools
                                  notices = skillNotices @ mcpNotices
                                  close = closeAll mounts }
        }
