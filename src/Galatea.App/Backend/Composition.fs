namespace Galatea.App.Backend

open System.IO
open System.Threading
open System.Threading.Tasks
open Galatea.Agent
open Galatea.App
open Galatea.App.Media
open Galatea.App.Providers
open Galatea.App.Tools

/// The model and tools a backend runs with, and the owner of their live resources.
type internal Services =
    {
        model: Settings -> ModelAdapter
        tools: ToolAdapter list
        childTools: ToolAdapter list
        stop: Session -> string -> CancellationToken -> Task<Result<unit, string>>
        onSessionCleared: SessionId -> unit
        /// Optional components that did not start, reported when clients attach.
        notices: string list
        close: unit -> Task
    }

/// Builds services from configuration. The backend receives this as a function, so tests inject fakes.
type internal ServiceFactory = string -> HostConfiguration -> CancellationToken -> Task<Result<Services, string>>

/// The composition root: configuration in, provider adapter and tool set out.
module internal Composition =
    /// Reads a file stored under a Session directory, for attachments and images in model requests.
    let private sessionFiles directory (SessionId session) (FileRef file) =
        File.ReadAllBytes(Path.Combine(Config.storeDirectory directory, "sessions", session, file))

    let private imageExtension mediaType =
        match mediaType with
        | "image/jpeg" -> ".jpg"
        | "image/gif" -> ".gif"
        | "image/webp" -> ".webp"
        | _ -> ".png"

    let private describeImage path (image: PreparedImage) =
        let size =
            if image.width = image.sourceWidth && image.height = image.sourceHeight then
                $"%d{image.width}x%d{image.height}"
            else
                $"%d{image.width}x%d{image.height}, resized from %d{image.sourceWidth}x%d{image.sourceHeight}"

        $"Image %s{path} (%s{image.mediaType}, %s{size})."

    let private readImage (context: ToolContext) (path: string) bytes =
        bytes
        |> ImagePreparation.tryPrepareHigh
        |> Result.map (fun image ->
            let name =
                (Path.GetFileNameWithoutExtension path
                 |> Option.ofObj
                 |> Option.defaultValue "image")
                + imageExtension image.mediaType

            let saved = context.save name image.bytes
            [ Part.Text(describeImage path image); Part.Image(saved, image.mediaType) ])

    let readFile tracker =
        FileTools.read tracker BackendContent.maximumImageBytes (fun bytes -> ContentMedia.detect bytes None) readImage

    let private unconfigured _ : ModelAdapter =
        { stream =
            fun _ _ _ ->
                Task.FromResult(
                    Error
                        { kind = ProviderErrorKind.Authentication
                          message =
                            "No model is configured. Open /config or edit config.json to choose a provider and model, then open a new Session."
                          started = false
                          retryAfter = None }
                ) }

    let services: ServiceFactory =
        fun directory config cancellation ->
            let initialSecrets = Config.secretEnvironment config
            let registrations = RegistrationSources ChatGptAuth.createSource

            let excludedEnvironment settings =
                let current =
                    Config.load directory
                    |> Result.map Config.secretEnvironment
                    |> Result.defaultValue Set.empty

                let profile =
                    Config.sessionModel settings
                    |> Option.bind _.keyEnvironment
                    |> Option.map (fun name -> name.ToUpperInvariant())
                    |> Option.toList
                    |> Set.ofList

                Set.unionMany [ initialSecrets; current; profile ]


            task {
                match Sandbox.require directory with
                | Error message -> return Error message
                | Ok shell ->
                    let options =
                        { shell = shell
                          shellExcludedEnvironment = excludedEnvironment
                          fileRead = readFile
                          prepareImage =
                            ImagePreparation.tryPrepareHigh
                            >> Result.map (fun image -> image.mediaType, image.bytes)
                          mcp = config.mcp
                          skillDirectories = [ Path.Combine(directory, "skills") ] }

                    let! toolSet = ToolSet.create options cancellation

                    return
                        toolSet
                        |> Result.map (fun toolSet ->
                            let model settings =
                                match Config.sessionModel settings with
                                | Some configured ->
                                    ProviderScope(configured, sessionFiles directory, registrations).Adapter settings
                                | None -> unconfigured settings

                            { model = model
                              tools = List.map (HookRunner.decorate config.hooks) toolSet.tools
                              childTools = toolSet.childTools
                              stop = HookRunner.stop config.hooks
                              onSessionCleared = toolSet.onSessionCleared
                              notices = toolSet.notices
                              close = toolSet.close })
            }
