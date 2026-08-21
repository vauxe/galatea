namespace Galatea.App

open System
open System.IO
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open Galatea.Core
open Galatea.Runtime

type private PeerEndpoint =
    { name: string
      agentDirectory: string
      storeDirectory: string
      receiver: AgentId
      defaultThread: ThreadId
      configurationDigest: ContentDigest
      contentLimits: ContentLimits
      workLimits: AgentWorkLimits }

[<RequireQualifiedAccess>]
type private PeerDeliveryFailure =
    | Refused of string
    | Uncertain of string

[<RequireQualifiedAccess>]
type PeerMessagingFailure =
    | InvalidContentLimits
    | InvalidPeer of name: string * reason: string
    | DuplicateReceiver of AgentId
    | SelfPeer of name: string

module PeerMessaging =

    let private textContent (limits: ContentLimits) value =
        ExactText.tryCreate limits.maxInlineUtf8Bytes value
        |> Result.mapError (sprintf "%A")
        |> Result.bind (fun text ->
            StateContent.tryCreate limits [ AgentContent.Text text ]
            |> Result.mapError (sprintf "%A"))

    let private diagnostic (limits: ContentLimits) (status: string) (reason: string) =
        let root = JsonObject()
        root["status"] <- JsonValue.Create status
        root["reason"] <- JsonValue.Create reason

        root.ToJsonString()
        |> textContent limits
        |> Result.defaultWith (fun _ ->
            textContent limits "{\"status\":\"unavailable\"}"
            |> Result.defaultWith (fun failure -> invalidOp ("invalid peer diagnostic: " + failure)))

    let private configuration directory =
        AgentDirectory.select directory
        |> Result.mapError (sprintf "%A")
        |> Result.bind (AgentDirectory.loadConfig >> Result.mapError (sprintf "%A"))
        |> Result.bind (fun config ->
            let bytes = config |> AgentConfig.text |> ExactText.value |> Utf8.encode

            ContentDigest.compute bytes.LongLength bytes
            |> Result.mapError (sprintf "%A")
            |> Result.bind (fun digest ->
                HostConfig.parse config
                |> Result.mapError id
                |> Result.bind (fun host ->
                    LimitWiring.resolveLimits host.limits
                    |> Result.map (fun limits -> digest, limits))))

    let private resolve sender (configured: ConfiguredPeer) =
        let storeDirectory = Path.Combine(configured.agentDirectory, "store")

        match AgentInbox.inspectExternalState storeDirectory, configuration configured.agentDirectory with
        | Error failure, _ -> Error(sprintf "%A" failure)
        | _, Error failure -> Error failure
        | Ok state, Ok(digest, _) when AgentState.agent state = sender -> Error "a peer cannot address the sender"
        | Ok state, Ok(digest, limits) ->
            Ok
                { name = configured.name
                  agentDirectory = configured.agentDirectory
                  storeDirectory = storeDirectory
                  receiver = AgentState.agent state
                  defaultThread = AgentState.defaultThread state
                  configurationDigest = digest
                  contentLimits = limits.content
                  workLimits = limits.work }

    let private resolveAll sender configured =
        let rec collect receivers endpoints =
            function
            | [] -> Ok(List.rev endpoints)
            | peer :: tail ->
                match resolve sender peer with
                | Error reason -> Error(PeerMessagingFailure.InvalidPeer(peer.name, reason))
                | Ok endpoint when Set.contains endpoint.receiver receivers ->
                    Error(PeerMessagingFailure.DuplicateReceiver endpoint.receiver)
                | Ok endpoint -> collect (Set.add endpoint.receiver receivers) (endpoint :: endpoints) tail

        collect Set.empty [] configured

    let private parse limits (byName: Map<string, PeerEndpoint>) input =
        ToolJson.singleText "message" input
        |> Result.bind (MachineJson.parseObject "message arguments")
        |> Result.bind (fun root ->
            let unknown =
                root.EnumerateObject()
                |> Seq.tryFind (fun property -> property.Name <> "peer" && property.Name <> "message")

            match unknown with
            | Some property -> Error(sprintf "message does not accept field '%s'" property.Name)
            | None ->
                match root.TryGetProperty "peer", root.TryGetProperty "message" with
                | (true, peer), (true, message) when
                    peer.ValueKind = JsonValueKind.String
                    && message.ValueKind = JsonValueKind.String
                    && not (isNull (peer.GetString()))
                    && not (isNull (message.GetString()))
                    ->
                    match Map.tryFind (peer.GetString()) byName with
                    | None -> Error(sprintf "peer '%s' is not configured" (peer.GetString()))
                    | Some _ when String.IsNullOrWhiteSpace(message.GetString()) -> Error "message must not be blank"
                    | Some endpoint ->
                        ExactText.tryCreate limits.maxInlineUtf8Bytes (message.GetString())
                        |> Result.mapError (sprintf "%A")
                        |> Result.bind (fun text ->
                            StateContent.tryCreate limits [ AgentContent.Text text ]
                            |> Result.mapError (sprintf "%A"))
                        |> Result.map (fun content -> endpoint, content)
                | _ -> Error "message requires string fields 'peer' and 'message'")

    let private source sender =
        let principal =
            AuthenticatedPrincipal.tryCreate (AgentId.toText sender) "configured-local-agent-store"
            |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid peer principal: %A" failure))

        EventSource.tryCreate "galatea-peer-local" "agent-message" (Some principal)
        |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid peer source: %A" failure))

    let private verify endpoint =
        match AgentInbox.inspectExternalState endpoint.storeDirectory, configuration endpoint.agentDirectory with
        | Error failure, _ -> Error(sprintf "%A" failure)
        | _, Error failure -> Error failure
        | Ok state, Ok(digest, _) when
            AgentState.agent state <> endpoint.receiver
            || AgentState.defaultThread state <> endpoint.defaultThread
            || digest <> endpoint.configurationDigest
            ->
            Error "the configured peer identity changed"
        | Ok _, Ok _ -> Ok()

    let private deliver limits clock sender operationId endpoint message =
        verify endpoint
        |> Result.mapError PeerDeliveryFailure.Refused
        |> Result.bind (fun () ->
            EventId.derive [ AgentId.toText sender; operationId; "peer-message" ]
            |> Result.mapError (sprintf "%A" >> PeerDeliveryFailure.Refused))
        |> Result.bind (fun eventId ->
            AgentInbox.admitExternal
                endpoint.contentLimits
                endpoint.workLimits
                endpoint.storeDirectory
                eventId
                endpoint.defaultThread
                (source sender)
                EventKind.Input
                (StateContent.content message)
                (clock ())
            |> Result.mapError (fun failure ->
                match failure with
                | AgentInboxFailure.Store { reason = AgentStoreFailure.Storage _ } ->
                    PeerDeliveryFailure.Uncertain(sprintf "%A" failure)
                | _ -> PeerDeliveryFailure.Refused(sprintf "%A" failure))
            |> Result.map (fun (event, created) ->
                let root = JsonObject()
                root["status"] <- JsonValue.Create(if created then "delivered" else "existing")
                root["peer"] <- JsonValue.Create endpoint.name
                root["receiver"] <- JsonValue.Create(AgentId.toText endpoint.receiver)
                root["event"] <- JsonValue.Create(event |> AgentEvent.id |> EventId.toText)
                root.ToJsonString()))
        |> Result.bind (textContent limits >> Result.mapError PeerDeliveryFailure.Uncertain)

    let create limits clock sender configured =
        if limits.maxInlineUtf8Bytes < 512L || limits.maxParts < 1 then
            Error PeerMessagingFailure.InvalidContentLimits
        else
            resolveAll sender configured
            |> Result.map (fun endpoints ->
                let byName =
                    endpoints |> List.map (fun endpoint -> endpoint.name, endpoint) |> Map.ofList

                let run operationId effect =
                    match effect with
                    | Effect.CallTool request ->
                        match parse limits byName (ToolRequest.input request) with
                        | Error failure -> EffectResult.Refused(diagnostic limits "refused" failure)
                        | Ok(endpoint, message) ->
                            match deliver limits clock sender operationId endpoint message with
                            | Ok content -> EffectResult.Returned(Some content)
                            | Error(PeerDeliveryFailure.Refused failure) ->
                                EffectResult.Refused(diagnostic limits "refused" failure)
                            | Error(PeerDeliveryFailure.Uncertain failure) ->
                                EffectResult.Unknown(diagnostic limits "uncertain" failure)
                    | _ -> EffectResult.Refused(diagnostic limits "refused" "message handles only tool calls")

                let handler =
                    { adapter = "peer:message"
                      policy = AttemptPolicy.Repeatable
                      recover =
                        Some(fun operationId effect cancellation ->
                            cancellation.ThrowIfCancellationRequested()
                            System.Threading.Tasks.Task.FromResult(Some(run operationId effect)))
                      execute =
                        fun operationId effect cancellation ->
                            cancellation.ThrowIfCancellationRequested()
                            System.Threading.Tasks.Task.FromResult(run operationId effect) }

                let names = endpoints |> List.map _.name |> List.toArray |> JsonSerializer.Serialize

                { name = "message"
                  description =
                    "Send one bounded message to a configured persistent peer. The peer alias cannot select an arbitrary store or grant authority."
                  inputSchema =
                    "{\"type\":\"object\",\"additionalProperties\":false,\"required\":[\"peer\",\"message\"],\"properties\":{\"peer\":{\"type\":\"string\",\"enum\":"
                    + names
                    + "},\"message\":{\"type\":\"string\",\"minLength\":1}}}"
                  handler = handler })
