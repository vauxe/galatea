namespace Galatea.Core

module Assemble =

    // Every public budget is an int. One value above Int32.MaxValue therefore preserves the only overflow distinction
    // admission needs without allocating unbounded arithmetic for impossible frames.
    let private aboveMaximumBudget = int64 System.Int32.MaxValue + 1L

    let private addMeasure left right =
        if left >= aboveMaximumBudget - right then
            aboveMaximumBudget
        else
            left + right

    let private sumMeasure values = values |> Seq.fold addMeasure 0L

    let private decimalLength (value: int64) =
        int64 (Utf8.byteCount (value.ToString(System.Globalization.CultureInfo.InvariantCulture)))

    let private textMeasure (value: string) = int64 (Utf8.byteCount value)

    // Measure the same UTF-8 length-prefixed structure used by Canonical.fields without allocating a string of that
    // size. Empty roles, sources, containers, and protocol cases remain visible to the deterministic measure.
    let private fieldMeasure valueMeasure =
        sumMeasure [ decimalLength valueMeasure; 1L; valueMeasure ]

    let private fieldsMeasure valueMeasures =
        valueMeasures |> Seq.map fieldMeasure |> sumMeasure

    let private optionalMeasure =
        function
        | None -> fieldsMeasure [ textMeasure "none" ]
        | Some valueMeasure -> fieldsMeasure [ textMeasure "some"; valueMeasure ]

    let private contentMeasure =
        function
        | Text text -> fieldsMeasure [ textMeasure "text"; textMeasure text ]
        | Image blob ->
            if blob.byteLength <= 0L then
                aboveMaximumBudget
            else
                let metadata =
                    fieldsMeasure
                        [ textMeasure "image"
                          textMeasure blob.hash
                          textMeasure blob.mediaType
                          decimalLength blob.byteLength ]

                // A conservative native-image measure: fixed request structure plus base64-scale payload.
                let payload =
                    if blob.byteLength > (aboveMaximumBudget - 4096L) / 4L then
                        aboveMaximumBudget
                    else
                        4096L + blob.byteLength * 4L

                addMeasure metadata payload
        | Referenced reference ->
            fieldsMeasure
                [ textMeasure "referenced"
                  textMeasure (ContentRef.render reference)
                  textMeasure reference.blob.hash
                  textMeasure reference.blob.mediaType
                  decimalLength reference.blob.byteLength ]

    let partsMeasure parts =
        parts |> Seq.map contentMeasure |> sumMeasure

    let private outcomeMeasure outcome =
        fieldsMeasure [ textMeasure "outcome"; outcome |> ToolOutcome.project |> partsMeasure ]

    let private messagePartMeasure =
        function
        | MessagePart.Content part -> fieldsMeasure [ textMeasure "content"; contentMeasure part ]
        | MessagePart.ToolCall call ->
            let (ToolCallId(SemanticSeq sequence, index)) = call.id
            let (ToolName name) = call.contract.name
            let (Digest digest) = call.contract.contractDigest
            let (ToolArgs args) = call.args

            fieldsMeasure
                [ textMeasure "call"
                  decimalLength sequence
                  decimalLength (int64 index)
                  textMeasure name
                  textMeasure digest
                  textMeasure args ]
        | MessagePart.ToolResult(ToolCallId(SemanticSeq sequence, index), outcome) ->
            fieldsMeasure
                [ textMeasure "result"
                  decimalLength sequence
                  decimalLength (int64 index)
                  outcomeMeasure outcome ]

    let private messageMeasureWithArtifactUtf8Bytes artifactUtf8Bytes message =
        let sourceMeasure =
            message.source
            |> Option.map (fun (SemanticSeq sequence) -> decimalLength sequence)
            |> optionalMeasure

        let roleMeasure =
            match message.role with
            | User(Principal principal) -> fieldsMeasure [ textMeasure "user"; textMeasure principal ]
            | Agent -> fieldsMeasure [ textMeasure "agent" ]
            | Tool -> fieldsMeasure [ textMeasure "tool" ]

        let contentMeasure = message.content |> Seq.map messagePartMeasure |> sumMeasure

        let artifactMeasure = artifactUtf8Bytes |> optionalMeasure

        fieldsMeasure [ sourceMeasure; roleMeasure; contentMeasure; artifactMeasure ]

    let messageMeasure message =
        message
        |> messageMeasureWithArtifactUtf8Bytes (message.artifact |> Option.map textMeasure)

    let messagesMeasure messages =
        messages |> Seq.map messageMeasure |> sumMeasure

    let private catalogMeasure catalog =
        catalog.tools
        |> Seq.map (fun tool ->
            let (ToolName name) = tool.tool
            let (Digest digest) = tool.contract.contractDigest

            fieldsMeasure
                [ textMeasure name
                  textMeasure digest
                  textMeasure tool.description
                  (tool.schema |> Option.map textMeasure |> optionalMeasure) ])
        |> sumMeasure

    let private frame label parts =
        match parts with
        | [] -> []
        | content -> Text(label + "\n") :: content @ [ Text "\n\n" ]

    let frameSystem (genesis: Genesis) (StandingMaterial standing) =
        frame "Constitution — seeded required context:" genesis.constitution
        @ frame "Standing material — App-supplied, furnished every model call:" standing

    let private elisionText (cut: ElisionCut) =
        let (SemanticSeq first) = cut.first
        let (SemanticSeq last) = cut.last

        sprintf "semantic history seq %d..%d omitted" first last

    let private elisionParts cut =
        frame "Elision — substrate projection metadata:" [ Text(elisionText cut) ]

    let private elisionBefore systemMeasure (SemanticSeq firstKept) =
        let cut =
            { first = SemanticSeq 1L
              last = SemanticSeq(firstKept - 1L) }

        cut, addMeasure systemMeasure (partsMeasure (elisionParts cut))

    let systemParts prompt =
        prompt.system
        @ (prompt.elision |> Option.map elisionParts |> Option.defaultValue [])

    // The frame total is a plain sum of its three parts. Only leaf values carry the length-prefixed measure; prefixing
    // the aggregates too would make budget arithmetic self-referential (the measure of the total depends on the digits
    // of the total) and force an inverse search, for no gain — the budget is a heuristic capacity, not a wire format.
    let private frameMeasureFrom systemMeasure recentMeasure catalogMeasure =
        sumMeasure [ systemMeasure; recentMeasure; catalogMeasure ]

    let frameMeasure prompt =
        frameMeasureFrom
            (partsMeasure (systemParts prompt))
            (messagesMeasure prompt.recent)
            (catalogMeasure prompt.catalog)

    type FrameDraft =
        private
            { systemParts: ContentPart list
              elisionCut: ElisionCut option
              messages: Message list
              toolCatalog: ToolCatalogView
              semanticHead: SemanticSeq
              systemMeasure: int64
              catalogMeasure: int64 }

    type private SemanticGroup =
        { first: SemanticSeq
          messages: Message list
          measure: int64
          replyLed: bool }

    type private HistoryGroup =
        { first: SemanticSeq
          messagesNewestFirst: Message list
          measure: int64
          replyLed: bool }

    type HistoryWindow =
        private
            { budgetUnits: int64
              groupsNewestFirst: HistoryGroup list
              recentMeasure: int64
              semanticHead: SemanticSeq }

    type FrameProjection =
        private
            { systemParts: ContentPart list
              groups: SemanticGroup array
              messages: Message list
              toolCatalog: ToolCatalogView
              semanticHead: SemanticSeq
              systemMeasure: int64
              baseElisionCut: ElisionCut option
              baseSystemMeasure: int64
              recentMeasure: int64
              catalogMeasure: int64 }

    // Runtime can materialize only the newest artifact payloads that fit the frame's aggregate capacity. The first
    // payload outside that window remains as a UTF-8-length-only cutoff: Core derives its exact structural measure while
    // choosing a complete suffix, but can never render a frame that would require an unavailable payload.
    type ArtifactWindow =
        private
            { materialized: Map<SemanticSeq, string>
              cutoff: (SemanticSeq * int64) option }

    module ArtifactWindow =

        let empty =
            { materialized = Map.empty
              cutoff = None }

        let ofMap materialized =
            { materialized = materialized
              cutoff = None }

        let withCutoff source artifactUtf8Bytes window =
            let (SemanticSeq sequence) = source

            if sequence < 1L then
                invalidArg (nameof source) "an artifact cutoff source must be positive"

            if artifactUtf8Bytes < 0L || artifactUtf8Bytes > int64 System.Int32.MaxValue then
                invalidArg
                    (nameof artifactUtf8Bytes)
                    "artifact cutoff UTF-8 byte length is outside the supported frame capacity"

            if Map.containsKey source window.materialized then
                invalidArg (nameof source) "an artifact cutoff cannot also be materialized"

            { window with
                cutoff = Some(source, artifactUtf8Bytes) }

        let add source artifact window =
            match window.cutoff with
            | Some(cutoffSource, _) when cutoffSource = source ->
                invalidArg (nameof source) "an artifact cutoff cannot also be materialized"
            | _ ->
                { window with
                    materialized = Map.add source artifact window.materialized }

    // The canonical Event -> Message projection is also used by App's standing-frame admission proof. Keeping one
    // projector prevents that proof from drifting from assembly.
    let projectEventAt source =
        function
        | Input(principal, parts) ->
            { source = Some source
              role = User principal
              content = parts |> List.map MessagePart.Content
              artifact = None }
        | Reply parts ->
            { source = Some source
              role = Agent
              content = ReplyPart.project source parts
              artifact = None }
        | ToolResolved(id, outcome) ->
            { source = Some source
              role = Tool
              content = [ MessagePart.ToolResult(id, outcome) ]
              artifact = None }

    module HistoryWindow =

        let empty (budget: FrameBudget) =
            { budgetUnits = int64 (max 0 budget.units)
              groupsNewestFirst = []
              recentMeasure = 0L
              semanticHead = SemanticSeq 0L }

        // A frame can contain only a newest complete-group suffix. Once adding the next older group exceeds the whole
        // frame budget, that group and every predecessor can never re-enter a later frame.
        let private retainNewest budgetUnits groupsNewestFirst =
            match groupsNewestFirst with
            | [] -> [], 0L
            | newest :: older ->
                let rec take measure keptReversed =
                    function
                    | [] -> List.rev keptReversed, measure
                    | group :: tail ->
                        let nextMeasure = addMeasure measure group.measure

                        if nextMeasure > budgetUnits then
                            List.rev keptReversed, measure
                        else
                            take nextMeasure (group :: keptReversed) tail

                take newest.measure [ newest ] older

        let append event (window: HistoryWindow) =
            let (SemanticSeq head) = window.semanticHead
            let source = SemanticSeq(head + 1L)
            let message = projectEventAt source event
            let messageMeasureValue = messageMeasure message

            let groupsNewestFirst =
                match event, window.groupsNewestFirst with
                | ToolResolved _, newest :: older when newest.replyLed ->
                    { newest with
                        messagesNewestFirst = message :: newest.messagesNewestFirst
                        measure = addMeasure newest.measure messageMeasureValue }
                    :: older
                | _ ->
                    { first = source
                      messagesNewestFirst = [ message ]
                      measure = messageMeasureValue
                      replyLed =
                        match event with
                        | Reply _ -> true
                        | Input _
                        | ToolResolved _ -> false }
                    :: window.groupsNewestFirst

            let retained, retainedMeasure = retainNewest window.budgetUnits groupsNewestFirst

            { window with
                groupsNewestFirst = retained
                recentMeasure = retainedMeasure
                semanticHead = source }

        let ofEvents budget events =
            (empty budget, events) ||> List.fold (fun window event -> append event window)

        let retainedEventCount (window: HistoryWindow) =
            window.groupsNewestFirst |> List.sumBy (_.messagesNewestFirst.Length)

    // Inputs are independently meaningful append-order facts. A reply and the ordered tool outcomes immediately
    // following it form one indivisible group. This boundary is about causal projection, not whether cadence rests.
    let private group first replyLed messages =
        { first = first
          messages = messages
          measure = messagesMeasure messages
          replyLed = replyLed }

    let private projectGroupsFrom firstSequence events =
        let indexed =
            events
            |> List.mapi (fun index event -> SemanticSeq(firstSequence + int64 index), event)

        let rec takeToolOutcomes collected =
            function
            | (source, (ToolResolved _ as event)) :: tail ->
                takeToolOutcomes (projectEventAt source event :: collected) tail
            | remaining -> List.rev collected, remaining

        let rec collect groups =
            function
            | [] -> List.rev groups
            | (source, (Reply _ as event)) :: tail ->
                let outcomes, remaining = takeToolOutcomes [] tail
                let messages = projectEventAt source event :: outcomes

                collect (group source true messages :: groups) remaining
            | (source, event) :: tail -> collect (group source false [ projectEventAt source event ] :: groups) tail

        collect [] indexed

    let private prepareFrom
        (system: ContentPart list)
        systemMeasure
        (catalog: ToolCatalogView)
        catalogMeasureValue
        (window: HistoryWindow)
        =
        let groups =
            window.groupsNewestFirst
            |> List.rev
            |> List.map (fun retained ->
                { first = retained.first
                  messages = List.rev retained.messagesNewestFirst
                  measure = retained.measure
                  replyLed = retained.replyLed })
            |> List.toArray

        let messages = groups |> Array.toList |> List.collect _.messages

        let baseElisionCut, baseSystemMeasure =
            match Array.tryHead groups with
            | Some firstGroup when firstGroup.first > SemanticSeq 1L ->
                let cut, framedSystemMeasure = elisionBefore systemMeasure firstGroup.first
                Some cut, framedSystemMeasure
            | Some _
            | None -> None, systemMeasure

        { systemParts = system
          groups = groups
          messages = messages
          toolCatalog = catalog
          semanticHead = window.semanticHead
          systemMeasure = systemMeasure
          baseElisionCut = baseElisionCut
          baseSystemMeasure = baseSystemMeasure
          recentMeasure = window.recentMeasure
          catalogMeasure = catalogMeasureValue }

    let private mandatoryMaterial (genesis: Genesis) (standing: StandingMaterial) (catalog: ToolCatalogView) =
        let system = frameSystem genesis standing
        let systemMeasure = partsMeasure system
        let catalogMeasureValue = catalogMeasure catalog
        system, systemMeasure, catalogMeasureValue

    let private prepareLazy
        (budgetUnits: int64)
        (genesis: Genesis)
        (standing: StandingMaterial)
        (catalog: ToolCatalogView)
        (window: unit -> HistoryWindow)
        : Result<FrameProjection, FrameOverflow> =
        let system, systemMeasure, catalogMeasureValue =
            mandatoryMaterial genesis standing catalog

        let mandatory = frameMeasureFrom systemMeasure 0 catalogMeasureValue

        if mandatory > budgetUnits then
            Error
                { budgetUnits = budgetUnits
                  requiredUnits = mandatory }
        else
            Ok(prepareFrom system systemMeasure catalog catalogMeasureValue (window ()))

    let prepareWindow genesis standing catalog (window: HistoryWindow) =
        prepareLazy window.budgetUnits genesis standing catalog (fun () -> window)

    let private prepareEvents budget genesis standing catalog events =
        let budgetUnits = int64 (max 0 budget.units)

        prepareLazy budgetUnits genesis standing catalog (fun () -> HistoryWindow.ofEvents budget events)

    let private canonicalContent =
        function
        | Text text -> Canonical.fields [ "text"; text ]
        | Image blob ->
            Canonical.fields
                [ "image"
                  blob.hash
                  blob.mediaType
                  blob.byteLength.ToString(System.Globalization.CultureInfo.InvariantCulture) ]
        | Referenced reference ->
            Canonical.fields
                [ "referenced"
                  reference.preview
                  reference.blob.hash
                  reference.blob.mediaType
                  reference.blob.byteLength.ToString(System.Globalization.CultureInfo.InvariantCulture) ]

    let private canonicalOutcome outcome =
        outcome |> ToolOutcome.project |> List.map canonicalContent |> Canonical.fields

    let private canonicalMessagePart =
        function
        | MessagePart.Content part -> Canonical.fields [ "content"; canonicalContent part ]
        | MessagePart.ToolCall call ->
            let (ToolCallId(SemanticSeq sequence, index)) = call.id
            let (ToolName name) = call.contract.name
            let (Digest digest) = call.contract.contractDigest
            let (ToolArgs args) = call.args

            Canonical.fields
                [ "call"
                  sequence.ToString(System.Globalization.CultureInfo.InvariantCulture)
                  index.ToString(System.Globalization.CultureInfo.InvariantCulture)
                  name
                  digest
                  args ]
        | MessagePart.ToolResult(ToolCallId(SemanticSeq sequence, index), outcome) ->
            Canonical.fields
                [ "result"
                  sequence.ToString(System.Globalization.CultureInfo.InvariantCulture)
                  index.ToString(System.Globalization.CultureInfo.InvariantCulture)
                  canonicalOutcome outcome ]

    let private digestFrame systemParts elisionCut recentMessages catalog =
        let (CatalogRevision catalogRevision) = catalog.revision

        let system = systemParts |> List.map canonicalContent |> Canonical.fields

        let elision =
            elisionCut
            |> Option.map (fun (cut: ElisionCut) ->
                let (SemanticSeq first) = cut.first
                let (SemanticSeq last) = cut.last

                Canonical.fields
                    [ first.ToString(System.Globalization.CultureInfo.InvariantCulture)
                      last.ToString(System.Globalization.CultureInfo.InvariantCulture) ])
            |> Canonical.optional

        let recent =
            recentMessages
            |> List.map (fun message ->
                let source =
                    message.source
                    |> Option.map (fun (SemanticSeq sequence) -> sprintf "%d" sequence)
                    |> Canonical.optional

                let role =
                    match message.role with
                    | User(Principal principal) -> Canonical.fields [ "user"; principal ]
                    | Agent -> Canonical.fields [ "agent" ]
                    | Tool -> Canonical.fields [ "tool" ]

                Canonical.fields
                    [ source
                      role
                      (message.content |> List.map canonicalMessagePart |> Canonical.fields)
                      Canonical.optional message.artifact ])
            |> Canonical.fields

        let material = Canonical.fields [ system; elision; recent; catalogRevision ]

        ContentAddress.digest material

    let finalize (draft: FrameDraft) =
        { system = draft.systemParts
          elision = draft.elisionCut
          recent = draft.messages
          catalog = draft.toolCatalog
          basedOn = draft.semanticHead
          frameDigest = digestFrame draft.systemParts draft.elisionCut draft.messages draft.toolCatalog }

    let oldestProjectedSource (projection: FrameProjection) =
        match projection.messages |> List.choose _.source with
        | [] -> None
        | sources -> Some(List.min sources)

    let private attachArtifacts artifacts (messages: Message list) =
        messages
        |> List.map (fun message ->
            { message with
                artifact = message.source |> Option.bind (fun source -> Map.tryFind source artifacts) })

    let private withProjectedGroups semanticHead (groups: SemanticGroup array) (projection: FrameProjection) =
        let messages = groups |> Array.toList |> List.collect _.messages

        let baseElisionCut, baseSystemMeasure =
            match Array.tryHead groups with
            | Some firstGroup when firstGroup.first > SemanticSeq 1L ->
                let cut, framedSystemMeasure =
                    elisionBefore projection.systemMeasure firstGroup.first

                Some cut, framedSystemMeasure
            | Some _
            | None -> None, projection.systemMeasure

        { projection with
            groups = groups
            messages = messages
            semanticHead = semanticHead
            baseElisionCut = baseElisionCut
            baseSystemMeasure = baseSystemMeasure
            recentMeasure = messagesMeasure messages }

    let private projectionWithArtifacts (artifacts: ArtifactWindow) (projection: FrameProjection) =
        artifacts.cutoff
        |> Option.iter (fun (source, _) ->
            match projection.messages |> List.filter (fun message -> message.source = Some source) with
            | [ { role = Agent } ] -> ()
            | [] -> invalidOp "artifact cutoff is outside the prepared semantic projection"
            | _ -> invalidOp "artifact cutoff does not identify exactly one model reply")

        let groups =
            projection.groups
            |> Array.map (fun group ->
                let messages = attachArtifacts artifacts.materialized group.messages

                let measure =
                    messages
                    |> Seq.map (fun message ->
                        match artifacts.cutoff, message.source with
                        | Some(cutoffSource, artifactUtf8Bytes), Some source when source = cutoffSource ->
                            if message.artifact.IsSome then
                                invalidOp "artifact cutoff payload was also materialized"

                            messageMeasureWithArtifactUtf8Bytes (Some artifactUtf8Bytes) message
                        | _ -> messageMeasure message)
                    |> sumMeasure

                { group with
                    messages = messages
                    measure = measure })

        let projected = withProjectedGroups projection.semanticHead groups projection

        { projected with
            recentMeasure = groups |> Seq.map _.measure |> sumMeasure }

    let private leadingToolResultCount events =
        let rec count total =
            function
            | ToolResolved _ :: tail -> count (total + 1) tail
            | _ -> total

        count 0 events

    let private appendEvents (projection: FrameProjection) extra =
        match extra with
        | [] -> projection
        | _ ->
            let (SemanticSeq head) = projection.semanticHead
            let extraGroups = projectGroupsFrom (head + 1L) extra

            let groups =
                match List.rev (Array.toList projection.groups) with
                | newest :: olderReversed when newest.replyLed ->
                    let leadingCount = leadingToolResultCount extra

                    if leadingCount = 0 then
                        Array.append projection.groups (List.toArray extraGroups)
                    else
                        let leading, remaining = List.splitAt leadingCount extraGroups
                        let leadingMessages = leading |> List.collect _.messages
                        let mergedMessages = newest.messages @ leadingMessages

                        let merged =
                            { newest with
                                messages = mergedMessages
                                measure = messagesMeasure mergedMessages }

                        List.rev olderReversed @ (merged :: remaining) |> List.toArray
                | _ -> Array.append projection.groups (List.toArray extraGroups)

            withProjectedGroups (SemanticSeq(head + int64 extra.Length)) groups projection

    let draftPrepared (budget: FrameBudget) (projection: FrameProjection) : Result<FrameDraft, FrameOverflow> =
        let budgetUnits = int64 (max 0 budget.units)

        let mandatory =
            frameMeasureFrom projection.systemMeasure 0 projection.catalogMeasure

        let frameDraft recent elision framedSystemMeasure =
            { systemParts = projection.systemParts
              elisionCut = elision
              messages = recent
              toolCatalog = projection.toolCatalog
              semanticHead = projection.semanticHead
              systemMeasure = framedSystemMeasure
              catalogMeasure = projection.catalogMeasure }

        if mandatory > budgetUnits then
            Error
                { budgetUnits = budgetUnits
                  requiredUnits = mandatory }
        else
            let fullMeasure =
                frameMeasureFrom projection.baseSystemMeasure projection.recentMeasure projection.catalogMeasure

            if fullMeasure <= budgetUnits then
                Ok(frameDraft projection.messages projection.baseElisionCut projection.baseSystemMeasure)
            else
                let groups = projection.groups
                let mutable index = groups.Length - 1
                let mutable suffixMeasure = 0L
                let mutable best: (int * ElisionCut * int64) option = None

                let mutable minimumClosed = if groups.Length = 1 then Some fullMeasure else None

                while index >= 0 do
                    let group = groups.[index]
                    suffixMeasure <- addMeasure suffixMeasure group.measure

                    if index > 0 then
                        let cut, framedSystemMeasure = elisionBefore projection.systemMeasure group.first

                        let required =
                            frameMeasureFrom framedSystemMeasure suffixMeasure projection.catalogMeasure

                        if minimumClosed.IsNone then
                            minimumClosed <- Some required

                        if required <= budgetUnits then
                            best <- Some(index, cut, framedSystemMeasure)

                    index <- index - 1

                match best with
                | Some(start, cut, framedSystemMeasure) ->
                    let recent = groups.[start..] |> Array.toList |> List.collect _.messages
                    Ok(frameDraft recent (Some cut) framedSystemMeasure)
                | None ->
                    Error
                        { budgetUnits = budgetUnits
                          requiredUnits = minimumClosed |> Option.defaultValue aboveMaximumBudget }

    let draftPreparedWithArtifacts budget artifacts projection =
        let drafted =
            projection |> projectionWithArtifacts artifacts |> draftPrepared budget

        match drafted, artifacts.cutoff with
        | Ok draft, Some(source, _) when draft.messages |> List.exists (fun message -> message.source = Some source) ->
            invalidOp "artifact cutoff was not outside the fitted semantic suffix"
        | _ -> drafted

    let fitsAppendedWithArtifacts budget artifacts projection extra =
        appendEvents projection extra
        |> draftPreparedWithArtifacts budget artifacts
        |> Result.isOk

    let draft budget genesis standing catalog events =
        prepareEvents budget genesis standing catalog events
        |> Result.bind (draftPrepared budget)

    let draftWindow genesis standing catalog (window: HistoryWindow) =
        prepareWindow genesis standing catalog window
        |> Result.bind (draftPrepared { units = int window.budgetUnits })

    let assemble budget genesis standing catalog events =
        match draft budget genesis standing catalog events with
        | Ok frame -> Fit(finalize frame)
        | Error overflow -> Overflow overflow

    let assembleWindow genesis standing catalog window =
        match draftWindow genesis standing catalog window with
        | Ok frame -> Fit(finalize frame)
        | Error overflow -> Overflow overflow
