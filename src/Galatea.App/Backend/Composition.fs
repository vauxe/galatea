namespace Galatea.App

open System.IO
open System.Threading
open System.Threading.Tasks
open Galatea.Agent
open Galatea.App.Providers
open Galatea.App.Tools

/// The model and tools a backend runs with, and the owner of their live resources.
type internal Services =
    {
        model: Settings -> ModelAdapter
        tools: ToolAdapter list
        /// Optional components that did not start, reported to clients once.
        notices: string list
        close: unit -> Task
    }

/// Builds services from configuration. The backend receives this as a function, so tests inject fakes.
type internal ServiceFactory = string -> HostConfiguration -> CancellationToken -> Task<Result<Services, string>>

/// The composition root: configuration in, provider adapter and tool set out.
module internal Composition =
    /// The core store lives beside the old store, which it neither reads nor changes.
    let storeDirectory directory = Path.Combine(directory, "agent")

    /// Reads a file stored under a Session directory, for attachments and images in model requests.
    let private sessionFiles directory (SessionId session) (FileRef file) =
        File.ReadAllBytes(Path.Combine(storeDirectory directory, "sessions", session, file))

    /// Fixed services, for tests and embedders that build their own model and tools.
    let fixedServices model tools : ServiceFactory =
        fun _ _ _ ->
            Task.FromResult(
                Ok
                    { model = model
                      tools = tools
                      notices = []
                      close = fun () -> Task.CompletedTask }
            )

    /// Shell runs on the host unless a Docker Sandbox is configured; permission rules govern both.
    let private shellBackend directory (config: HostConfiguration) =
        match config.sandbox with
        | None -> Ok ShellBackend.Host
        | Some sandbox ->
            DockerSandbox.activate directory sandbox
            |> Result.map ShellBackend.DockerSandbox
            |> Result.mapError _.Message

    let services: ServiceFactory =
        fun directory config cancellation ->
            task {
                match shellBackend directory config with
                | Error message -> return Error message
                | Ok shell ->
                    let options =
                        { shell = Some shell
                          imageInput = fst (ModelCapabilities.image config.model config.model.model)
                          mcp = config.mcp
                          skillDirectories = [ Path.Combine(directory, "skills") ]
                          pluginsDirectory = Path.Combine(directory, "plugins")
                          plugins = config.plugins }

                    let! toolSet = ToolSet.create options cancellation

                    return
                        toolSet
                        |> Result.map (fun toolSet ->
                            { model = ProviderAdapters.create config.model (sessionFiles directory)
                              tools = toolSet.tools
                              notices = toolSet.notices
                              close = toolSet.close })
            }
