namespace Galatea.App

open System
open System.Globalization
open System.Text.Json
open System.Text.Json.Serialization
open Galatea.Core
open Galatea.Runtime
open Galatea.App.ProviderProtocol

[<RequireQualifiedAccess>]
type ProviderBridgeFailure =
    | InvalidEnvelopeLimit
    | ReservedToolName

module ProviderBridge =

    let private serializerOptions =
        let options = JsonSerializerOptions()
        options.UnmappedMemberHandling <- JsonUnmappedMemberHandling.Disallow
        options.Converters.Add(JsonFSharpConverter())
        options

    let private quoted value = JsonSerializer.Serialize value

    let private instant (Instant value) =
        value.ToString(CultureInfo.InvariantCulture)

    let private referenceText kind reference =
        let preview =
            reference
            |> ExactContentRef.preview
            |> Option.map (ExactText.value >> quoted)
            |> Option.defaultValue "null"

        sprintf
            "[%s digest=%s media_type=%s bytes=%d preview=%s]"
            kind
            (reference |> ExactContentRef.digest |> ContentDigest.toText)
            (reference |> ExactContentRef.mediaType |> quoted)
            (ExactContentRef.byteLength reference)
            preview

    let private renderAgentContent =
        function
        | AgentContent.Text text -> ExactText.value text
        | AgentContent.Media reference -> referenceText "media" reference
        | AgentContent.Reference reference -> referenceText "reference" reference

    let private renderStateContent content =
        content
        |> StateContent.content
        |> List.map renderAgentContent
        |> String.concat "\n"

    let private sourceText source =
        let principal =
            match EventSource.authenticatedPrincipal source with
            | None -> " principal=null assurance=null"
            | Some value ->
                " principal="
                + quoted (AuthenticatedPrincipal.identity value)
                + " assurance="
                + quoted (AuthenticatedPrincipal.assurance value)

        "adapter="
        + quoted (EventSource.adapter source)
        + " channel="
        + quoted (EventSource.channel source)
        + principal

    let private historySourceText =
        function
        | HistorySource.Event source -> "event " + sourceText source
        | HistorySource.Agent id -> "agent=" + quoted (AgentId.toText id)
        | HistorySource.Operation id -> "operation=" + quoted (OperationId.toText id)

    let private eventKindText =
        function
        | EventKind.Input -> "input"
        | EventKind.Startup -> "startup"
        | EventKind.Reminder -> "reminder"
        | EventKind.OperationChange -> "operation_change"
        | EventKind.Continuation -> "continuation"

    let private historyKindText =
        function
        | HistoryCandidateKind.Event kind -> "event:" + eventKindText kind
        | HistoryCandidateKind.Reply -> "reply"
        | HistoryCandidateKind.StateChange -> "state_change"
        | HistoryCandidateKind.Operation -> "operation"
        | HistoryCandidateKind.Observation -> "observation"
        | HistoryCandidateKind.Failure -> "failure"

    let private evidenceRefText =
        function
        | EvidenceRef.Event id -> "event:" + EventId.toText id
        | EvidenceRef.History id -> "history:" + HistoryId.toText id
        | EvidenceRef.Content digest -> "content:" + ContentDigest.toText digest

    let private evidenceText evidence =
        evidence |> Evidence.references |> List.map evidenceRefText |> String.concat ","

    let private goalStatusText =
        function
        | GoalStatus.Active -> "active"
        | GoalStatus.Deferred reason -> "deferred:" + (reason |> NonBlankText.text |> ExactText.value)
        | GoalStatus.Completed(reason, evidence) ->
            "completed:"
            + (reason |> NonBlankText.text |> ExactText.value)
            + ";evidence="
            + evidenceText evidence
        | GoalStatus.Retired reason -> "retired:" + (reason |> NonBlankText.text |> ExactText.value)

    let private memoryKindText =
        function
        | MemoryKind.Note -> "note"
        | MemoryKind.DirectStatement -> "direct_statement"
        | MemoryKind.Observation -> "observation"
        | MemoryKind.Inference metadata ->
            "inference;confidence="
            + (metadata.confidence |> Confidence.value).ToString(CultureInfo.InvariantCulture)
            + ";uncertainty="
            + (metadata.uncertainty |> NonBlankText.text |> ExactText.value)
        | MemoryKind.Summary metadata ->
            "summary;scope="
            + (metadata.scope |> NonBlankText.text |> ExactText.value)
            + ";known_omissions="
            + (metadata.knownOmissions |> NonBlankText.text |> ExactText.value)

    let private memoryPinText =
        function
        | MemoryPin.Unpinned -> "unpinned"
        | MemoryPin.Pinned -> "pinned"

    let private capabilityText =
        function
        | EffectCapability.State -> "state"
        | EffectCapability.Reply -> "reply"
        | EffectCapability.Reminder -> "reminder"
        | EffectCapability.Continue -> "continuation"
        | EffectCapability.Tool contract ->
            "tool:"
            + (contract |> ToolContractKey.name |> NonBlankText.text |> ExactText.value)

    let private systemText context =
        let thread = ModelContext.thread context
        let profile = ModelContext.profile context

        let capabilities =
            context
            |> ModelContext.capabilities
            |> EffectCapabilities.values
            |> List.map capabilityText
            |> String.concat "\n"

        let omissions = ModelContext.omissions context

        String.concat
            "\n\n"
            [ "[instruction]\n" + (context |> ModelContext.instruction |> renderStateContent)
              "[decision_format]\n"
              + (context |> ModelContext.decisionFormat |> renderStateContent)
              sprintf
                  "[thread]\nid=%s turn=%d working_directory=%s"
                  (thread |> ThreadContext.id |> ThreadId.toText)
                  (ThreadContext.turn thread)
                  (thread
                   |> ThreadContext.workingDirectory
                   |> NonBlankText.text
                   |> ExactText.value
                   |> quoted)
              "[profile]\n" + (profile |> Profile.content |> renderStateContent)
              "[capabilities]\n" + capabilities
              sprintf "[omitted]\ngoals=%d history=%d memories=%d" omissions.goals omissions.history omissions.memories ]

    let private blobRef reference =
        { hash = reference |> ExactContentRef.digest |> ContentDigest.toText
          mediaType = ExactContentRef.mediaType reference
          byteLength = ExactContentRef.byteLength reference }

    let private contentParts content =
        content
        |> StateContent.content
        |> List.map (function
            | AgentContent.Text text -> ContentPart.Text(ExactText.value text)
            | AgentContent.Media reference -> ContentPart.Image(blobRef reference)
            | AgentContent.Reference reference ->
                ContentPart.Referenced
                    { blob = blobRef reference
                      preview =
                        reference
                        |> ExactContentRef.preview
                        |> Option.map ExactText.value
                        |> Option.defaultValue "" })

    let private message role content = { role = role; content = content }

    let private goalMessage goal =
        let label =
            sprintf
                "[goal id=%s status=%s]\n"
                (goal |> Goal.id |> GoalId.toText)
                (goal |> Goal.status |> goalStatusText |> quoted)

        message (User(Principal "galatea-context")) (Text label :: (goal |> Goal.content |> contentParts))

    let private memoryMessage memory =
        let body = Memory.body memory

        let label =
            sprintf
                "[memory id=%s kind=%s pin=%s evidence=%s]\n"
                (memory |> Memory.id |> MemoryItemId.toText)
                (body |> MemoryBody.kind |> memoryKindText |> quoted)
                (memory |> Memory.pin |> memoryPinText |> quoted)
                (body |> MemoryBody.evidence |> evidenceText |> quoted)

        message (User(Principal "galatea-context")) (Text label :: (body |> MemoryBody.content |> contentParts))

    let private historyMessage history =
        let kind = HistoryCandidate.kind history

        let role =
            match kind with
            | HistoryCandidateKind.Reply -> Agent
            | _ -> User(Principal "galatea-context")

        let label =
            sprintf
                "[history id=%s position=%d recorded_at=%s kind=%s source=%s]\n"
                (history |> HistoryCandidate.id |> HistoryId.toText)
                (history |> HistoryCandidate.position |> HistoryPosition.toInt64)
                (history |> HistoryCandidate.recordedAt |> instant)
                (historyKindText kind)
                (history |> HistoryCandidate.source |> historySourceText)

        let detail =
            match HistoryCandidate.detail history with
            | HistoryDetail.Empty -> [ Text "[empty]" ]
            | HistoryDetail.Unavailable -> [ Text "[unavailable]" ]
            | HistoryDetail.Available content -> contentParts content

        message role (Text label :: detail)

    let private eventMessage event =
        let label =
            sprintf
                "[triggering_event id=%s kind=%s source=%s]\n"
                (event |> AgentEvent.id |> EventId.toText)
                (event |> AgentEvent.kind |> eventKindText)
                (event |> AgentEvent.source |> sourceText)

        message
            (User(Principal "galatea-event"))
            (Text label
             :: (event
                 |> AgentEvent.content
                 |> List.map (function
                     | AgentContent.Text text -> Text(ExactText.value text)
                     | AgentContent.Media reference -> Image(blobRef reference)
                     | AgentContent.Reference reference ->
                         Referenced
                             { blob = blobRef reference
                               preview =
                                 reference
                                 |> ExactContentRef.preview
                                 |> Option.map ExactText.value
                                 |> Option.defaultValue "" })))

    let private offeredTools publications context =
        let capabilities =
            context |> ModelContext.capabilities |> EffectCapabilities.values |> Set.ofList

        publications
        |> List.filter (fun publication ->
            publication
            |> ToolPublication.contract
            |> EffectCapability.Tool
            |> fun tool -> Set.contains tool capabilities)

    let private frameFor identity publications context =
        let offered = offeredTools publications context

        let allowState =
            context
            |> ModelContext.capabilities
            |> EffectCapabilities.contains EffectCapability.State

        let allowReminders =
            context
            |> ModelContext.capabilities
            |> EffectCapabilities.contains EffectCapability.Reminder

        let allowContinuation =
            context
            |> ModelContext.capabilities
            |> EffectCapabilities.contains EffectCapability.Continue

        let tools =
            DecisionProjection.targetDefinitions allowState allowReminders allowContinuation offered

        { system = [ Text(systemText context) ]
          recent =
            ((context |> ModelContext.goals |> List.map goalMessage)
             @ (context |> ModelContext.history |> List.map historyMessage)
             @ (context |> ModelContext.memories |> List.map memoryMessage))
            @ [ eventMessage (ModelContext.event context) ]
          tools = tools
          turn = identity |> ModelTurnId.fromIdentity |> Some },
        offered,
        allowState,
        allowReminders,
        allowContinuation

    let tryCreate contentLimits decisionLimits maximumEnvelopeBytes publications (client: ModelClient) =
        if maximumEnvelopeBytes <= 0L || maximumEnvelopeBytes > int64 Array.MaxLength then
            Error ProviderBridgeFailure.InvalidEnvelopeLimit
        elif
            publications
            |> List.exists (fun publication ->
                publication
                |> ToolPublication.contract
                |> ToolContractKey.name
                |> NonBlankText.text
                |> ExactText.value
                |> DecisionProjection.isReservedToolName)
        then
            Error ProviderBridgeFailure.ReservedToolName
        else
            let decide identity context cancellation =
                task {
                    let modelFrame, offered, allowState, allowReminders, allowContinuation =
                        frameFor identity publications context

                    let! response = client.respond modelFrame cancellation
                    let evidence = JsonSerializer.SerializeToUtf8Bytes(response, serializerOptions)

                    if evidence.LongLength > maximumEnvelopeBytes then
                        return AgentModelResult.Failed(Utf8.encode "provider response exceeded its limit")
                    else
                        match
                            DecisionProjection.decodeTarget
                                contentLimits
                                decisionLimits
                                allowState
                                allowReminders
                                allowContinuation
                                offered
                                response
                        with
                        | Ok decision -> return AgentModelResult.Decided(decision, evidence)
                        | Error reason -> return AgentModelResult.Refused(Utf8.encode reason)
                }

            Ok
                { adapter = client.adapter
                  decide = decide }
