namespace Galatea.App

[<RequireQualifiedAccess>]
type AgentActivationFailure =
    | Directory of AgentDirectoryError
    | Configuration of string
    | Limits of string
    | Plugins of AgentPluginsFailure
    | Sandbox of DockerSandboxFailure

type AgentActivation =
    private
        { directoryValue: AgentDirectory
          configurationValue: HostConfig
          limitsValue: ResolvedLimits
          pluginsValue: PluginActivation
          sandboxValue: DockerSandboxBinding option }

module AgentActivation =

    let directory activation = activation.directoryValue
    let configuration activation = activation.configurationValue
    let plugins activation = activation.pluginsValue
    let sandbox activation = activation.sandboxValue
    let internal limits activation = activation.limitsValue

    let internal activateWith activateSandbox path =
        AgentDirectory.select path
        |> Result.mapError AgentActivationFailure.Directory
        |> Result.bind (fun directory ->
            AgentDirectory.loadConfig directory
            |> Result.mapError AgentActivationFailure.Directory
            |> Result.bind (fun source ->
                HostConfig.parse source
                |> Result.mapError AgentActivationFailure.Configuration
                |> Result.bind (fun configuration ->
                    LimitWiring.resolveLimits configuration.limits
                    |> Result.mapError AgentActivationFailure.Limits
                    |> Result.bind (fun limits ->
                        AgentPlugins.activate (AgentDirectory.pluginsDirectory directory) configuration.plugins
                        |> Result.mapError AgentActivationFailure.Plugins
                        |> Result.bind (fun plugins ->
                            match configuration.sandbox with
                            | None ->
                                Ok
                                    { directoryValue = directory
                                      configurationValue = configuration
                                      limitsValue = limits
                                      pluginsValue = plugins
                                      sandboxValue = None }
                            | Some configured ->
                                activateSandbox (AgentDirectory.path directory) configured
                                |> Result.mapError AgentActivationFailure.Sandbox
                                |> Result.map (fun sandbox ->
                                    { directoryValue = directory
                                      configurationValue = configuration
                                      limitsValue = limits
                                      pluginsValue = plugins
                                      sandboxValue = Some sandbox }))))))

    let activate path =
        activateWith DockerSandbox.activate path
