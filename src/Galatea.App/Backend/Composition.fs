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
        writableChildTools: ToolAdapter list
        stop: Session -> string -> CancellationToken -> Task<Result<unit, string>>
        onSessionCleared: SessionId -> unit
        /// Optional components that did not start, reported when clients attach.
        notices: string list
        close: unit -> Task
    }

/// Builds services from configuration. The backend receives this as a function, so tests inject fakes.
type internal ServiceFactory = string -> ClientSettings.State -> CancellationToken -> Task<Result<Services, string>>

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
        fun directory settings cancellation ->
            let startup = settings.Current
            let initialSecrets = Config.secretEnvironment startup
            let registrations = RegistrationSources ChatGptAuth.createSource

            let secretEnvironment config =
                Set.union initialSecrets (Config.secretEnvironment config)

            let shellEnvironment binding =
                let config = settings.Current

                let profile =
                    Config.sessionModel binding
                    |> Option.bind _.keyEnvironment
                    |> Option.map (fun name -> name.ToUpperInvariant())
                    |> Option.toList
                    |> Set.ofList

                Set.union (secretEnvironment config) profile, config.passEnvironment


            task {
                match Sandbox.require directory with
                | Error message -> return Error message
                | Ok shell ->
                    let options =
                        { shell = shell
                          shellEnvironment = shellEnvironment
                          mcpEnvironment =
                            fun passed ->
                                ExecutionEnvironment.keepEnvironment (secretEnvironment settings.Current) passed
                          fileRead = readFile
                          prepareImage =
                            ImagePreparation.tryPrepareHigh
                            >> Result.map (fun image -> image.mediaType, image.bytes)
                          mcp = startup.mcp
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
                              tools =
                                toolSet.tools
                                |> List.map (fun adapter ->
                                    { adapter with
                                        run =
                                            fun context arguments cancellation ->
                                                (HookRunner.decorate settings.Current.hooks adapter).run
                                                    context
                                                    arguments
                                                    cancellation })
                              childTools = toolSet.childTools
                              writableChildTools = toolSet.writableChildTools
                              stop =
                                fun session text cancellation ->
                                    HookRunner.stop settings.Current.hooks session text cancellation
                              onSessionCleared = toolSet.onSessionCleared
                              notices = toolSet.notices
                              close = toolSet.close })
            }
