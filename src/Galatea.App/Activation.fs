namespace Galatea.App

open System
open System.Globalization
open System.IO
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime
open Galatea.App.ProviderProtocol

module internal Activation =

    open LimitWiring
    open ProviderWiring

    exception private ActivationAbort of string

    let private requireActivation =
        function
        | Ok value -> value
        | Error issue -> raise (ActivationAbort issue)

    let internal mountOptions (configured: ConfiguredMcp) : Mcp.MountOptions =
        { prefix = configured.prefix
          discoveryTimeout = TimeSpan.FromMilliseconds(float configured.discoveryTimeoutMilliseconds)
          callTimeout = TimeSpan.FromMilliseconds(float configured.callTimeoutMilliseconds)
          authority = configured.authority
          credential = configured.credential
          transport =
            match configured.transport with
            | ConfiguredMcpTransport.Stdio(maximum, command, arguments) ->
                Mcp.MountTransport.Stdio(maximum, command, arguments)
            | ConfiguredMcpTransport.Http(maximum, url) -> Mcp.MountTransport.Http(maximum, url) }

    let internal peerBindings limits maximumPeers config =
        PeerConfig.parse maximumPeers config
        |> Result.mapError (fun issue -> sprintf "peer configuration is invalid: %A" issue)
        |> Result.bind (fun peers ->
            let rec collect bindings =
                function
                | [] -> Ok(List.rev bindings)
                | peer :: tail ->
                    match AgentDirectory.select (PeerSpec.agentDirectory peer) with
                    | Error issue -> Error(sprintf "peer agent directory is invalid: %A" issue)
                    | Ok directory ->
                        match AgentDirectory.loadConfig directory with
                        | Error issue -> Error(sprintf "peer configuration is unavailable: %A" issue)
                        | Ok peerConfig ->
                            match HostConfig.parse peerConfig with
                            | Error issue -> Error(sprintf "peer configuration is invalid: %s" issue)
                            | Ok host ->
                                match resolveLimits host.limits with
                                | Error issue -> Error issue
                                | Ok resolved ->
                                    collect
                                        (PeerHostBinding.create peer resolved.admission (configDigest peerConfig)
                                         :: bindings)
                                        tail

            collect [] peers)

    let internal registrationNames registrations =
        registrations |> List.map (fun registration -> registration.discovery.name)

    let internal childRegistry
        (limits: ResolvedLimits)
        (configured: ConfiguredSubagents)
        (registrations: ToolRegistration list)
        =
        let byName =
            registrations
            |> List.groupBy (fun registration -> registration.discovery.name)
            |> Map.ofList

        let rec collect selected =
            function
            | [] ->
                ToolRegistry.tryCreate limits.publication configured.tools.Length (List.rev selected)
                |> Result.mapError (fun issue -> sprintf "child tool registry is invalid: %A" issue)
            | name :: tail ->
                match Map.tryFind name byName with
                | Some [ registration ] -> collect (registration :: selected) tail
                | Some _ -> Error(sprintf "subagent tool '%s' is ambiguous" name)
                | None -> Error(sprintf "subagent tool '%s' is not configured" name)

        collect [] configured.tools

    let internal activate
        (host: HostConfig)
        (limits: ResolvedLimits)
        (agentDirectory: string)
        (policyDigest: ContentDigest)
        (peerHostBindings: PeerHostBinding list)
        (agent: Agent)
        (dispatcher: DispatcherLease)
        (cancellation: CancellationToken)
        =
        task {
            let closures = ResizeArray<unit -> unit>()
            let mutable closed = 0

            let close () =
                if Interlocked.Exchange(&closed, 1) = 0 then
                    closures
                    |> Seq.rev
                    |> Seq.iter (fun dispose ->
                        try
                            dispose ()
                        with _ ->
                            ())

            try
                let provider = providerBase limits host.model agent |> requireActivation

                match provider with
                | ProviderBase.Wire(_, _, providerClose) -> closures.Add providerClose
                | ProviderBase.Stub _ -> ()

                let registrations = ResizeArray<ToolRegistration>()

                if host.tools.skills then
                    match
                        Skills.create
                            (Path.Combine(agentDirectory, "skills"))
                            limits.state
                            agent
                            limits.actionAttempts
                            limits.actionResources
                            limits.actionReservation
                    with
                    | Error issue -> raise (ActivationAbort(sprintf "skill activation failed: %A" issue))
                    | Ok(Some registration) -> registrations.Add registration
                    | Ok None -> ()

                match host.tools.local with
                | None -> ()
                | Some local ->
                    let authority =
                        LocalAuthority.tryCreate local.root (agentDirectory :: local.excluded)
                        |> Result.mapError (fun issue -> sprintf "local authority is invalid: %A" issue)
                        |> requireActivation

                    if local.files then
                        LocalTools.create
                            limits.localFiles
                            limits.state
                            authority
                            agent
                            limits.actionAttempts
                            limits.actionResources
                            limits.actionReservation
                        |> Result.mapError (fun issue -> sprintf "local tools are invalid: %A" issue)
                        |> requireActivation
                        |> List.iter registrations.Add

                    match local.shell with
                    | None -> ()
                    | Some shell ->
                        let shellAuthority =
                            ShellAuthority.tryCreate shell.program shell.arguments authority
                            |> Result.mapError (fun issue -> sprintf "shell authority is invalid: %A" issue)
                            |> requireActivation

                        Shell.create
                            limits.shell
                            limits.state
                            limits.localFiles
                            shellAuthority
                            (fun () -> DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() |> Instant)
                            agent
                            limits.actionAttempts
                            limits.actionResources
                            limits.actionReservation
                        |> Result.mapError (fun issue -> sprintf "shell tool is invalid: %A" issue)
                        |> requireActivation
                        |> registrations.Add

                for configured in host.tools.mcp do
                    let! values, client =
                        Mcp.mount
                            limits.state
                            limits.publication
                            host.limits.maximumTools
                            agent
                            limits.actionAttempts
                            limits.actionResources
                            limits.actionReservation
                            (mountOptions configured)

                    closures.Add client.dispose
                    values |> List.iter registrations.Add

                if not (List.isEmpty peerHostBindings) then
                    let endpoints =
                        PeerEndpoints.resolve agent peerHostBindings
                        |> Result.mapError (fun issue -> sprintf "peer endpoints are invalid: %A" issue)
                        |> requireActivation

                    PeerMessaging.create
                        endpoints
                        (fun () -> DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() |> Instant)
                        limits.content
                        limits.actionAttempts
                        limits.actionResources
                        limits.actionReservation
                    |> Result.mapError (fun issue -> sprintf "peer messaging is invalid: %A" issue)
                    |> requireActivation
                    |> registrations.Add

                let baseRegistrations = List.ofSeq registrations

                let childTools =
                    (match host.tools.subagents with
                     | None ->
                         ToolRegistry.tryCreate limits.publication 0 []
                         |> Result.mapError (fun issue -> sprintf "empty child registry is invalid: %A" issue)
                     | Some configured -> childRegistry limits configured baseRegistrations)
                    |> requireActivation

                match host.tools.subagents with
                | None -> ()
                | Some configured ->
                    if not (Directory.Exists configured.workingDirectory) then
                        raise (ActivationAbort "the configured subagent working directory does not exist")

                    let binding =
                        match provider with
                        | ProviderBase.Stub binding -> binding
                        | ProviderBase.Wire(account, client, _) -> targetBinding account client |> requireActivation

                    let environment = nonBlank 4096L configured.environment |> requireActivation

                    let workingDirectory =
                        nonBlank 16_384L configured.workingDirectory |> requireActivation

                    Subagents.create
                        limits.subagents
                        binding
                        environment
                        workingDirectory
                        (ToolRegistry.publications childTools)
                        agent
                        dispatcher
                        (fun () -> DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() |> Instant)
                        limits.actionAttempts
                        limits.actionResources
                        limits.actionReservation
                    |> Result.mapError (fun issue -> sprintf "subagent tool is invalid: %A" issue)
                    |> requireActivation
                    |> registrations.Add

                if host.tools.state then
                    StateTools.create
                        limits.reminders
                        limits.state
                        limits.status
                        limits.recall
                        (registrationNames (List.ofSeq registrations))
                        agent
                        dispatcher
                        (fun () -> DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() |> Instant)
                        limits.actionAttempts
                        limits.actionResources
                        limits.actionReservation
                    |> Result.mapError (fun issue -> sprintf "state tools are invalid: %A" issue)
                    |> requireActivation
                    |> List.iter registrations.Add

                let registry =
                    ToolRegistry.tryCreate limits.publication host.limits.maximumTools (List.ofSeq registrations)
                    |> Result.mapError (fun issue -> sprintf "tool registry is invalid: %A" issue)
                    |> requireActivation

                let activated = activateProvider limits registry provider |> requireActivation

                let runner: SubagentRunnerConfiguration option =
                    host.tools.subagents
                    |> Option.map (fun _ ->
                        { agent = agent
                          limits = limits.subagents
                          stateLimits = limits.state
                          loopLimits = limits.loop
                          workLimits = limits.work
                          contextCapacity = limits.contextCapacity
                          decision =
                            invalidSubagent limits.content "Use only the isolated scratch material and selected tools."
                          proposalFormat = invalidSubagent limits.content ProposalProjection.format
                          tools = childTools
                          model = activated.subagent
                          clock = fun () -> DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() |> Instant })

                return
                    Ok
                        { model = activated.model
                          decode = activated.decode
                          tools = registry
                          modelPolicyDigest = policyDigest
                          authorityPolicies =
                            registry
                            |> ToolRegistry.authorities
                            |> List.map (fun authority -> authority, policyDigest)
                          subagents = runner
                          close = close }
            with
            | ActivationAbort issue ->
                close ()
                return Error issue
            | failure ->
                close ()
                return Error failure.Message
        }
