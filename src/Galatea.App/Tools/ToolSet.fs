namespace Galatea.App.Tools

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Galatea.Agent
open Galatea.App.Common

/// Explicit inputs for the host's tool adapters.
type internal ToolSetOptions =
    {
        shell: Sandbox
        shellEnvironment: Settings -> Set<string> * Set<string>
        mcpEnvironment: Set<string> -> string -> bool
        /// The `read` adapter with the host's image support.
        fileRead: FileTracker -> ToolAdapter
        prepareImage: byte array -> Result<string * byte array, string>
        mcp: McpMountOptions list
        /// Directories whose subdirectories hold `SKILL.md` files.
        skillDirectories: string list
    }

/// The host's tool adapters and the owner of their live resources (MCP connections).
type internal ToolSet =
    {
        tools: ToolAdapter list
        childTools: ToolAdapter list
        writableChildTools: ToolAdapter list
        /// Optional MCP servers that did not start, and skipped Skills.
        notices: string list
        onSessionCleared: SessionId -> unit
        close: unit -> Task
    }

    interface IAsyncDisposable with
        member this.DisposeAsync() = ValueTask(this.close ())

module internal ToolSet =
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

    let private mountAll environment prepareImage (options: McpMountOptions list) (cancellation: CancellationToken) =
        let rec collect mounted notices remaining =
            task {
                match remaining with
                | [] -> return Ok(List.rev mounted, List.rev notices)
                | (mount: McpMountOptions) :: rest ->
                    let! result =
                        task {
                            try
                                return! McpToolAdapters.mount environment prepareImage mount cancellation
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

    /// Builds the file and shell tools, plus available Skills and MCP tools.
    /// A required MCP server that fails, or an invalid Skills directory, is an `Error`.
    let create (options: ToolSetOptions) (cancellation: CancellationToken) : Task<Result<ToolSet, string>> =
        task {
            match SkillTool.create options.skillDirectories with
            | Error reason -> return Error reason
            | Ok(skill, skillNotices) ->
                let! mounted = mountAll options.mcpEnvironment options.prepareImage options.mcp cancellation

                match mounted with
                | Error reason -> return Error reason
                | Ok(mounts, mcpNotices) ->
                    let tracker = FileTracker()

                    let read = options.fileRead tracker
                    let files = [ read; FileTools.edit tracker; FileTools.write tracker ]
                    let skills = Option.toList skill

                    let tools =
                        files
                        @ [ ShellTool.create
                                options.shell
                                options.shellEnvironment
                                (ShellAccess.Workspace NetworkAccess.Offline) ]
                        @ skills
                        @ (mounts |> List.collect _.tools)

                    match tools |> List.countBy _.spec.name |> List.tryFind (fun (_, count) -> count > 1) with
                    | Some(name, _) ->
                        do! closeAll mounts ()
                        return Error $"Two tools are named %s{name}."
                    | None ->
                        return
                            Ok
                                { tools = tools
                                  childTools =
                                    [ read
                                      ShellTool.create options.shell options.shellEnvironment ShellAccess.ReadOnly ]
                                    @ skills
                                  writableChildTools =
                                    files
                                    @ [ ShellTool.create
                                            options.shell
                                            options.shellEnvironment
                                            ShellAccess.ChildWorkspace ]
                                    @ skills
                                  notices = skillNotices @ mcpNotices
                                  onSessionCleared = tracker.ClearSession
                                  close = closeAll mounts }
        }
