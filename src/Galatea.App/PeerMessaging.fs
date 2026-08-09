namespace Galatea.App

open System
open System.Globalization
open System.IO
open System.Text.Json
open System.Threading
open Galatea.Core
open Galatea.Runtime

type PeerHostBinding =
    private
        { specValue: PeerSpec
          admissionLimitsValue: AdmissionLimits
          configurationDigestValue: ContentDigest }

module PeerHostBinding =
    let create spec admissionLimits configurationDigest =
        { specValue = spec
          admissionLimitsValue = admissionLimits
          configurationDigestValue = configurationDigest }

    let spec binding = binding.specValue
    let admissionLimits binding = binding.admissionLimitsValue
    let configurationDigest binding = binding.configurationDigestValue

type private PeerEndpoint =
    { name: PeerName
      agentDirectory: string
      receiver: AgentId
      admissionLimits: AdmissionLimits
      configurationDigest: ContentDigest }

type PeerEndpoints =
    private
        { senderValue: AgentId
          orderedValue: PeerEndpoint list
          byNameValue: Map<PeerName, PeerEndpoint> }

[<RequireQualifiedAccess>]
type PeerMessagingFailure =
    | NoPeers
    | DuplicatePeer of PeerName
    | SelfPeer of PeerName
    | PeerUnavailable of PeerName * AgentError
    | ResultCapacityTooSmall

[<RequireQualifiedAccess>]
type PeerDeliveryFailure =
    | UnknownPeer of PeerName
    | ReceiverUnavailable of PeerName * AgentError
    | ReceiverIdentityChanged of PeerName
    | Admission of PeerName * AdmissionError

type PeerDelivery =
    private
        { peerValue: PeerName
          receiverValue: AgentId
          eventValue: EventId
          dispositionValue: AdmissionDisposition }

module PeerDelivery =
    let peer value = value.peerValue
    let receiver value = value.receiverValue
    let event value = value.eventValue
    let disposition value = value.dispositionValue

module PeerEndpoints =

    let private storeDirectory spec =
        Path.Combine(PeerSpec.agentDirectory spec, "store")

    let private compareBinding left right =
        StringComparer.Ordinal.Compare(
            left |> PeerHostBinding.spec |> PeerSpec.name |> PeerName.value,
            right |> PeerHostBinding.spec |> PeerSpec.name |> PeerName.value
        )

    let resolve sender bindings =
        let rec collect byName ordered =
            function
            | [] ->
                if List.isEmpty ordered then
                    Error PeerMessagingFailure.NoPeers
                else
                    Ok
                        { senderValue = Agent.id sender
                          orderedValue = List.rev ordered
                          byNameValue = byName }
            | binding :: tail ->
                let spec = PeerHostBinding.spec binding
                let name = PeerSpec.name spec

                if Map.containsKey name byName then
                    Error(PeerMessagingFailure.DuplicatePeer name)
                else
                    match Agent.openExisting (storeDirectory spec) with
                    | Error failure -> Error(PeerMessagingFailure.PeerUnavailable(name, failure))
                    | Ok receiver when Agent.id receiver = Agent.id sender -> Error(PeerMessagingFailure.SelfPeer name)
                    | Ok receiver ->
                        let endpoint =
                            { name = name
                              agentDirectory = PeerSpec.agentDirectory spec
                              receiver = Agent.id receiver
                              admissionLimits = PeerHostBinding.admissionLimits binding
                              configurationDigest = PeerHostBinding.configurationDigest binding }

                        collect (Map.add name endpoint byName) (endpoint :: ordered) tail

        bindings |> List.sortWith compareBinding |> collect Map.empty []

    let names endpoints =
        endpoints.orderedValue |> List.map _.name

module PeerMessaging =

    [<Literal>]
    let authority = "galatea.peer-message"

    let private implementation =
        ContentDigest.compute 256L (Utf8.encode "galatea-local-peer-message-v1")
        |> Result.defaultWith (fun failure ->
            invalidOp (sprintf "could not identify the peer-message implementation: %A" failure))

    type private Request =
        { endpoint: PeerEndpoint
          message: StateContent }

    let private singleText input =
        match StateContent.content input with
        | [ AgentContent.Text text ] -> Ok(ExactText.value text)
        | _ -> Error "message input must be one JSON text value"

    let private parse endpoints contentLimits input =
        singleText input
        |> Result.bind (MachineJson.parseObject "message arguments")
        |> Result.bind (fun root ->
            let unknown =
                root.EnumerateObject()
                |> Seq.tryFind (fun property ->
                    not (
                        String.Equals(property.Name, "peer", StringComparison.Ordinal)
                        || String.Equals(property.Name, "message", StringComparison.Ordinal)
                    ))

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
                    match PeerName.tryCreate (peer.GetString()) with
                    | Error failure -> Error failure
                    | Ok peerName ->
                        match Map.tryFind peerName endpoints.byNameValue with
                        | None -> Error(sprintf "peer '%s' is not configured" (PeerName.value peerName))
                        | Some endpoint when String.IsNullOrWhiteSpace(message.GetString()) ->
                            Error "message must not be blank"
                        | Some endpoint ->
                            match ExactText.tryCreate contentLimits.maxInlineUtf8Bytes (message.GetString()) with
                            | Error failure -> Error(sprintf "message content is invalid: %A" failure)
                            | Ok text ->
                                StateContent.tryCreate contentLimits [ AgentContent.Text text ]
                                |> Result.mapError (fun failure -> sprintf "message content is invalid: %A" failure)
                                |> Result.map (fun content ->
                                    { endpoint = endpoint
                                      message = content })
                | _ -> Error "message requires string fields 'peer' and 'message'")

    let private source sender =
        let principal =
            AuthenticatedPrincipal.tryCreate (AgentId.toText sender) "configured-local-agent-store"
            |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid peer sender identity: %A" failure))

        EventSource.tryCreate "galatea-peer-local" "agent-message" (Some principal)
        |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid peer event source: %A" failure))

    let private deliverEndpoint endpoints action endpoint message admittedAt =
        let name = endpoint.name

        match Agent.openExisting (Path.Combine(endpoint.agentDirectory, "store")) with
        | Error failure -> Error(PeerDeliveryFailure.ReceiverUnavailable(name, failure))
        | Ok receiver when Agent.id receiver <> endpoint.receiver ->
            Error(PeerDeliveryFailure.ReceiverIdentityChanged name)
        | Ok receiver ->
            let upstream =
                UpstreamIdentity.tryCreate (ActionId.toText action)
                |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid peer delivery identity: %A" failure))

            let occurrence: EventOccurrence =
                { upstreamIdentity = upstream
                  thread = Agent.defaultThread receiver
                  source = source endpoints.senderValue
                  kind = EventKind.Input
                  content = StateContent.content message
                  admittedAt = admittedAt }

            match Admission.admit endpoint.admissionLimits receiver occurrence with
            | Error failure -> Error(PeerDeliveryFailure.Admission(name, failure))
            | Ok admitted ->
                Ok
                    { peerValue = name
                      receiverValue = Agent.id receiver
                      eventValue = admitted |> AdmissionResult.event |> AgentEvent.id
                      dispositionValue = AdmissionResult.disposition admitted }

    let internal deliver endpoints action peer message admittedAt =
        match Map.tryFind peer endpoints.byNameValue with
        | None -> Error(PeerDeliveryFailure.UnknownPeer peer)
        | Some endpoint -> deliverEndpoint endpoints action endpoint message admittedAt

    let private resultContent maximum contentLimits value =
        ToolResult.text maximum contentLimits "{\"status\":\"unavailable\"}" value

    let private diagnostic = ToolResult.diagnostic

    let private evidence maximum contentLimits delivery =
        let status =
            match PeerDelivery.disposition delivery with
            | AdmissionDisposition.Created -> "delivered"
            | AdmissionDisposition.Existing -> "existing"

        JsonSerializer.Serialize
            {| status = status
               peer = delivery |> PeerDelivery.peer |> PeerName.value
               receiver = delivery |> PeerDelivery.receiver |> AgentId.toText
               event = delivery |> PeerDelivery.event |> EventId.toText |}
        |> resultContent maximum contentLimits

    let private adapter endpoints clock maximum contentLimits =
        let prepare input =
            match parse endpoints contentLimits input with
            | Error failure -> Error(diagnostic maximum contentLimits "refused" failure)
            | Ok request ->
                Ok(fun invocation (cancellation: CancellationToken) ->
                    task {
                        if cancellation.IsCancellationRequested then
                            return
                                ToolInvocation.Refused(
                                    diagnostic
                                        maximum
                                        contentLimits
                                        "refused"
                                        "message dispatch was cancelled before IO",
                                    Some ResourceUsage.zero
                                )
                        else
                            let action = invocation |> ToolInvocationRequest.attempt |> ActionAttempt.action

                            return
                                match deliverEndpoint endpoints action request.endpoint request.message (clock ()) with
                                | Ok delivered ->
                                    ToolInvocation.Completed(
                                        evidence maximum contentLimits delivered,
                                        Some ResourceUsage.zero
                                    )
                                | Error failure ->
                                    ToolInvocation.Uncertain(
                                        diagnostic maximum contentLimits "uncertain" (sprintf "%A" failure),
                                        None
                                    )
                    })

        let reconcile recovery (cancellation: CancellationToken) =
            task {
                let attempt = ToolRecoveryRequest.attempt recovery

                match parse endpoints contentLimits (ActionAttempt.request attempt) with
                | Error failure ->
                    return
                        ToolReconciliation.ProvenStopped(
                            diagnostic maximum contentLimits "refused" failure,
                            Some ResourceUsage.zero
                        )
                | Ok _ when cancellation.IsCancellationRequested ->
                    return
                        ToolReconciliation.StillUnknown(
                            Some(diagnostic maximum contentLimits "uncertain" "message recovery was cancelled"),
                            None
                        )
                | Ok request ->
                    return
                        match
                            deliverEndpoint
                                endpoints
                                (ActionAttempt.action attempt)
                                request.endpoint
                                request.message
                                (clock ())
                        with
                        | Ok delivered ->
                            ToolReconciliation.ProvenStopped(
                                evidence maximum contentLimits delivered,
                                Some ResourceUsage.zero
                            )
                        | Error failure ->
                            ToolReconciliation.StillUnknown(
                                Some(diagnostic maximum contentLimits "uncertain" (sprintf "%A" failure)),
                                None
                            )
            }

        ToolAdapter.create implementation prepare reconcile

    let private credential endpoints =
        let fields =
            endpoints.orderedValue
            |> List.collect (fun endpoint ->
                [ endpoint.name |> PeerName.value
                  endpoint.agentDirectory
                  endpoint.receiver |> AgentId.toText
                  endpoint.configurationDigest |> ContentDigest.toText
                  (endpoint.admissionLimits |> AdmissionLimits.totalCapacityUnits)
                      .ToString(CultureInfo.InvariantCulture)
                  (endpoint.admissionLimits |> AdmissionLimits.recoveryReserveUnits)
                      .ToString(CultureInfo.InvariantCulture) ])

        Canonical.fields ("galatea-local-peer-bindings-v1" :: fields)
        |> Utf8.encode
        |> fun bytes -> ContentDigest.compute bytes.LongLength bytes
        |> Result.defaultWith (fun failure ->
            invalidOp (sprintf "could not bind peer-message configuration: %A" failure))
        |> ContentDigest.toText

    let create endpoints clock contentLimits attemptLimits resources reservation =
        let maximum =
            min contentLimits.maxInlineUtf8Bytes (ActionAttemptLimits.maximumResultBytes attemptLimits)

        if maximum < 512L then
            Error PeerMessagingFailure.ResultCapacityTooSmall
        else
            let binding =
                ActionBinding.tryCreate "galatea-peer-local" implementation authority (credential endpoints)
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "could not construct peer-message binding: %A" failure))

            let repeatability =
                Repeatability.tryDeduplicated
                    "the receiving ingress deduplicates the sender agent and committed action identity"
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "could not construct peer-message repeatability: %A" failure))

            let peerNames =
                endpoints
                |> PeerEndpoints.names
                |> List.map PeerName.value
                |> List.toArray
                |> JsonSerializer.Serialize

            let schema =
                "{\"type\":\"object\",\"additionalProperties\":false,\"required\":[\"peer\",\"message\"],\"properties\":{\"peer\":{\"type\":\"string\",\"enum\":"
                + peerNames
                + "},\"message\":{\"type\":\"string\",\"minLength\":1}}}"

            Ok
                { discovery =
                    { name = "message"
                      description =
                        "Send one bounded message to a host-configured persistent peer. The peer alias cannot select an arbitrary path or grant authority."
                      inputSchema = schema
                      adapter = adapter endpoints clock maximum contentLimits }
                  grant =
                    { binding = binding
                      limits = attemptLimits
                      resources = resources
                      reservation = reservation
                      notificationRule = None
                      safety =
                        { effect = Some ActionEffectKind.Mutating
                          repeatability = Some repeatability
                          conflicts = Some ConflictScope.broad
                          recovery = Some RecoveryRule.ReconcileOrRepeat } }
                  availability = ToolAvailability.Published }
