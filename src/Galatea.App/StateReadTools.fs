namespace Galatea.App

open System
open System.Globalization
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

module internal StateReadTools =

    let internal statusImplementation =
        ContentDigest.compute 256L (Utf8.encode "galatea-status-v2")
        |> Result.defaultWith (fun failure ->
            invalidOp (sprintf "could not identify the status implementation: %A" failure))

    let internal recallImplementation =
        ContentDigest.compute 256L (Utf8.encode "galatea-recall-v1")
        |> Result.defaultWith (fun failure ->
            invalidOp (sprintf "could not identify the recall implementation: %A" failure))

    let private singleText = ToolJson.singleText "state tool"
    let private unknownField = ToolJson.unknownField
    let private required = ToolJson.required "reminder tool"
    let private stringValue = ToolJson.stringValue ""
    let private integer64 = ToolJson.integer64 ""
    let private integer32 = ToolJson.integer32 ""
    let private optional = ToolJson.optional

    let private parseStatus input =
        singleText input
        |> Result.bind (MachineJson.parseObject "status arguments")
        |> Result.bind (fun root ->
            match unknownField Set.empty root with
            | Some field -> Error(sprintf "status does not accept field '%s'" field)
            | None -> Ok())

    let private recallScope name value =
        stringValue name value
        |> Result.bind (fun text ->
            match text with
            | "history" -> Ok RecallScope.History
            | "memory" -> Ok RecallScope.Memory
            | "content" -> Ok RecallScope.Content
            | _ -> Error(sprintf "recall field '%s' has an unsupported value" name))

    let private parseRecall limits input =
        singleText input
        |> Result.bind (MachineJson.parseObject "recall arguments")
        |> Result.bind (fun root ->
            let allowed =
                Set.ofList
                    [ "scope"
                      "text"
                      "source"
                      "kind"
                      "identity"
                      "from"
                      "until"
                      "continuation"
                      "page_size" ]

            match unknownField allowed root with
            | Some field -> Error(sprintf "recall does not accept field '%s'" field)
            | None ->
                match
                    optional "scope" recallScope root,
                    optional "text" stringValue root,
                    optional "source" stringValue root,
                    optional "kind" stringValue root,
                    optional "identity" stringValue root,
                    optional "from" integer64 root,
                    optional "until" integer64 root,
                    optional "continuation" stringValue root,
                    optional "page_size" integer32 root
                with
                | Ok scope,
                  Ok text,
                  Ok source,
                  Ok kind,
                  Ok identity,
                  Ok fromValue,
                  Ok untilValue,
                  Ok continuation,
                  Ok pageSize ->
                    let requestedPageSize =
                        pageSize |> Option.defaultValue (min 8 (RecallLimits.maximumPageSize limits))

                    if requestedPageSize < 1 || requestedPageSize > RecallLimits.maximumPageSize limits then
                        Error "recall field 'page_size' is outside the configured bound"
                    else
                        Ok
                            { filter =
                                { scope = scope
                                  text = text
                                  source = source
                                  kind = kind
                                  identity = identity
                                  fromInclusive = fromValue |> Option.map Instant
                                  untilInclusive = untilValue |> Option.map Instant }
                              continuation = continuation
                              pageSize = requestedPageSize }
                | Error failure, _, _, _, _, _, _, _, _
                | _, Error failure, _, _, _, _, _, _, _
                | _, _, Error failure, _, _, _, _, _, _
                | _, _, _, Error failure, _, _, _, _, _
                | _, _, _, _, Error failure, _, _, _, _
                | _, _, _, _, _, Error failure, _, _, _
                | _, _, _, _, _, _, Error failure, _, _
                | _, _, _, _, _, _, _, Error failure, _
                | _, _, _, _, _, _, _, _, Error failure -> Error failure)

    let private resultContent maximum contentLimits value =
        ToolResult.text maximum contentLimits "{\"status\":\"unavailable\"}" value

    let private diagnostic = ToolResult.diagnostic

    let private addString (target: JsonObject) (name: string) (value: string) = target[name] <- JsonValue.Create(value)

    let private addInt64 (target: JsonObject) (name: string) (value: int64) = target[name] <- JsonValue.Create(value)

    let private addBool (target: JsonObject) (name: string) (value: bool) = target[name] <- JsonValue.Create(value)

    let private addOptionalString target name = Option.iter (addString target name)

    let private addOptionalInt64 target name = Option.iter (addInt64 target name)

    let private instantValue (Instant value) = value

    let private contentNode content =
        let parts = JsonArray()

        content
        |> StateContent.content
        |> List.iter (fun part ->
            let value = JsonObject()

            match part with
            | AgentContent.Text text ->
                addString value "kind" "text"
                addString value "text" (ExactText.value text)
            | AgentContent.Media reference
            | AgentContent.Reference reference ->
                addString
                    value
                    "kind"
                    (match part with
                     | AgentContent.Media _ -> "media"
                     | AgentContent.Reference _ -> "reference"
                     | AgentContent.Text _ -> invalidOp "content part kind changed during serialization")

                addString value "digest" (reference |> ExactContentRef.digest |> ContentDigest.toText)
                addString value "media_type" (ExactContentRef.mediaType reference)
                addInt64 value "byte_length" (ExactContentRef.byteLength reference)

                reference
                |> ExactContentRef.preview
                |> Option.iter (ExactText.value >> addString value "preview")

            parts.Add value)

        parts

    let private statusItemNode item =
        let value = JsonObject()
        addString value "identity" (StatusItem.identity item)
        addOptionalString value "thread" (StatusItem.thread item)
        addOptionalInt64 value "position" (StatusItem.position item)
        addOptionalInt64 value "revision" (StatusItem.revision item)
        addString value "state" (StatusItem.state item)
        addOptionalString value "detail" (StatusItem.detail item)
        addOptionalInt64 value "at" (StatusItem.at item |> Option.map instantValue)
        addOptionalString value "working_directory" (StatusItem.workingDirectory item)
        value

    let private statusPageNode includeItems page =
        let value = JsonObject()
        addInt64 value "total" (StatusPage.total page)

        addBool value "truncated" (StatusPage.truncated page || (not includeItems && StatusPage.total page > 0L))

        let items = JsonArray()

        if includeItems then
            StatusPage.items page |> List.iter (statusItemNode >> items.Add)

        value["items"] <- items
        value

    let private statusLimitNode limit =
        let value = JsonObject()
        addString value "name" (StatusLimitSnapshot.name limit)
        addInt64 value "consumed" (StatusLimitSnapshot.consumed limit)
        addInt64 value "ordinary_reserved" (StatusLimitSnapshot.ordinaryReserved limit)
        addInt64 value "recovery_reserved" (StatusLimitSnapshot.recoveryReserved limit)
        addInt64 value "maximum" (StatusLimitSnapshot.maximum limit)
        addInt64 value "protected" (StatusLimitSnapshot.protectedUnits limit)
        addInt64 value "ordinary_available" (StatusLimitSnapshot.ordinaryAvailable limit)
        addBool value "near_exhaustion" (StatusLimitSnapshot.nearExhaustion limit)
        value

    let private statusPayload maximumTools (offeredTools: string list) includeItems includeProfile snapshot =
        let root = JsonObject()
        addString root "status" "ok"
        let profile = StatusSnapshot.profile snapshot
        let profileNode = JsonObject()
        addInt64 profileNode "revision" (profile |> Profile.revision |> Revision.toInt64)

        if includeProfile then
            profileNode["content"] <- profile |> Profile.content |> contentNode
        else
            addString profileNode "content_omitted" "result_capacity"

        root["profile"] <- profileNode

        [ "goals", StatusSnapshot.goals snapshot
          "active_threads", StatusSnapshot.activeThreads snapshot
          "pending_events", StatusSnapshot.pendingEvents snapshot
          "recorded_model_calls", StatusSnapshot.recordedModelCalls snapshot
          "rejected_model_calls", StatusSnapshot.rejectedModelCalls snapshot
          "undispatched_actions", StatusSnapshot.undispatchedActions snapshot
          "open_actions", StatusSnapshot.openActions snapshot
          "uncertain_outcomes", StatusSnapshot.uncertainOutcomes snapshot
          "may_still_run_effects", StatusSnapshot.mayStillRunEffects snapshot
          "exhausted_recovery", StatusSnapshot.exhaustedRecovery snapshot
          "active_reminders", StatusSnapshot.activeReminders snapshot
          "blocked_work", StatusSnapshot.blockedWork snapshot ]
        |> List.iter (fun (name, page) -> root[name] <- statusPageNode includeItems page)

        StatusSnapshot.latestAcceptedEvent snapshot
        |> Option.iter (fun event -> root["latest_accepted_event"] <- statusItemNode event)

        let tools = offeredTools |> List.distinct |> List.sort
        let displayedTools = tools |> List.truncate maximumTools
        let toolPage = JsonObject()
        addInt64 toolPage "total" (int64 tools.Length)
        let toolItems = JsonArray()

        if includeItems then
            displayedTools |> List.iter (fun tool -> toolItems.Add(JsonValue.Create(tool)))

        addBool
            toolPage
            "truncated"
            (displayedTools.Length < tools.Length
             || (not includeItems && not (List.isEmpty tools)))

        toolPage["items"] <- toolItems
        root["offered_tools"] <- toolPage
        let limits = JsonArray()

        StatusSnapshot.limits snapshot |> List.iter (statusLimitNode >> limits.Add)

        root["limits"] <- limits
        root.ToJsonString()

    let private recallScopeText =
        function
        | RecallScope.History -> "history"
        | RecallScope.Memory -> "memory"
        | RecallScope.Content -> "content"

    let private recallExactnessText =
        function
        | RecallExactness.Exact -> "exact"
        | RecallExactness.Reference -> "reference"
        | RecallExactness.Summary -> "summary"
        | RecallExactness.Unavailable -> "unavailable"

    let private recallItemNode includeContent item =
        let value = JsonObject()
        addString value "scope" (item |> RecallItem.scope |> recallScopeText)
        addString value "identity" (RecallItem.identity item)
        addOptionalInt64 value "revision" (RecallItem.revision item)
        addOptionalInt64 value "recorded_at" (RecallItem.recordedAt item |> Option.map instantValue)
        addString value "kind" (RecallItem.kind item)
        let sources = JsonArray()

        RecallItem.sources item
        |> List.iter (fun source -> sources.Add(JsonValue.Create(source)))

        value["sources"] <- sources
        addBool value "sources_truncated" (RecallItem.sourcesTruncated item)
        addString value "exactness" (item |> RecallItem.exactness |> recallExactnessText)
        addOptionalString value "content_identity" (RecallItem.contentIdentity item)
        addOptionalString value "unavailable_reason" (RecallItem.unavailableReason item)

        match RecallItem.content item with
        | Some content when includeContent ->
            value["content"] <- contentNode content
            addString value "delivery" "inline"
        | Some _ ->
            addString value "delivery" "reference"
            addString value "content_omitted" "result_capacity"
        | None -> addString value "delivery" "unavailable"

        value

    let private recallPayload includeContent page =
        let root = JsonObject()
        addString root "status" "ok"
        let items = JsonArray()

        RecallPage.items page |> List.iter (recallItemNode includeContent >> items.Add)

        root["items"] <- items
        addOptionalString root "continuation" (RecallPage.continuation page)
        root.ToJsonString()

    let private fits maximum value = int64 (Utf8.byteCount value) <= maximum

    type private ReadResult =
        | ReadCompleted of StateContent
        | ReadRefused of StateContent

    let private statusRead maximum contentLimits stateLimits statusLimits offeredTools activeAt agent =
        match Status.read statusLimits stateLimits activeAt agent with
        | Error failure -> ReadRefused(diagnostic maximum contentLimits "refused" (sprintf "%A" failure.reason))
        | Ok snapshot ->
            let maximumTools = StatusLimits.maximumItems statusLimits
            let full = statusPayload maximumTools offeredTools true true snapshot

            if fits maximum full then
                ReadCompleted(resultContent maximum contentLimits full)
            else
                let compact = statusPayload maximumTools offeredTools false false snapshot

                if fits maximum compact then
                    ReadCompleted(resultContent maximum contentLimits compact)
                else
                    ReadRefused(diagnostic maximum contentLimits "refused" "status metadata exceeds result capacity")

    let rec private recallRead maximum contentLimits recallLimits stateLimits agent request includeContent =
        match Recall.search recallLimits stateLimits agent request with
        | Error failure -> ReadRefused(diagnostic maximum contentLimits "refused" (sprintf "%A" failure.reason))
        | Ok page ->
            let serialized = recallPayload includeContent page

            if fits maximum serialized then
                ReadCompleted(resultContent maximum contentLimits serialized)
            elif request.pageSize > 1 then
                recallRead
                    maximum
                    contentLimits
                    recallLimits
                    stateLimits
                    agent
                    { request with
                        pageSize = max 1 (request.pageSize / 2) }
                    includeContent
            elif includeContent then
                recallRead maximum contentLimits recallLimits stateLimits agent request false
            else
                ReadRefused(
                    diagnostic
                        maximum
                        contentLimits
                        "refused"
                        "one recall result cannot fit the configured result capacity"
                )

    let private invocationResult =
        function
        | ReadCompleted content -> ToolInvocation.Completed(content, Some ResourceUsage.zero)
        | ReadRefused content -> ToolInvocation.Refused(content, Some ResourceUsage.zero)

    let private reconciliationResult =
        function
        | ReadCompleted content
        | ReadRefused content -> ToolReconciliation.ProvenStopped(content, Some ResourceUsage.zero)

    let internal statusAdapter maximum contentLimits stateLimits statusLimits offeredTools clock agent =
        let read () =
            statusRead maximum contentLimits stateLimits statusLimits offeredTools (clock ()) agent

        let prepare input =
            match parseStatus input with
            | Error failure -> Error(diagnostic maximum contentLimits "refused" failure)
            | Ok() -> Ok(fun _ (_: CancellationToken) -> task { return read () |> invocationResult })

        let reconcile request (_: CancellationToken) =
            task {
                let input = request |> ToolRecoveryRequest.attempt |> ActionAttempt.request

                match parseStatus input with
                | Error failure ->
                    return
                        diagnostic maximum contentLimits "refused" failure
                        |> fun content -> ToolReconciliation.ProvenStopped(content, Some ResourceUsage.zero)
                | Ok() -> return read () |> reconciliationResult
            }

        ToolAdapter.create statusImplementation prepare reconcile

    let internal recallAdapter maximum contentLimits recallLimits stateLimits agent =
        let read request =
            recallRead maximum contentLimits recallLimits stateLimits agent request true

        let prepare input =
            match parseRecall recallLimits input with
            | Error failure -> Error(diagnostic maximum contentLimits "refused" failure)
            | Ok request -> Ok(fun _ (_: CancellationToken) -> task { return read request |> invocationResult })

        let reconcile request (_: CancellationToken) =
            task {
                let input = request |> ToolRecoveryRequest.attempt |> ActionAttempt.request

                match parseRecall recallLimits input with
                | Error failure ->
                    return
                        diagnostic maximum contentLimits "refused" failure
                        |> fun content -> ToolReconciliation.ProvenStopped(content, Some ResourceUsage.zero)
                | Ok recallRequest -> return read recallRequest |> reconciliationResult
            }

        ToolAdapter.create recallImplementation prepare reconcile
