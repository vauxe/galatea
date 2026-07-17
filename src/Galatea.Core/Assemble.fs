namespace Galatea.Core

module Assemble =

    // Every public budget is an int. One value above Int32.MaxValue therefore preserves the only overflow distinction
    // admission needs without allocating unbounded arithmetic for impossible frames.
    let private aboveMaximumBudget = int64 System.Int32.MaxValue + 1L

    let private addCharge left right =
        if left >= aboveMaximumBudget - right then
            aboveMaximumBudget
        else
            left + right

    let private sumCharge values = values |> Seq.fold addCharge 0L

    let private decimalLength (value: int64) =
        int64 (value.ToString(System.Globalization.CultureInfo.InvariantCulture).Length)

    // Charge the same length-prefixed structure used by Canonical.fields without allocating a string of that size.
    // This makes empty roles, sources, containers, and protocol cases visible to the budget instead of treating them
    // as free. It remains a deterministic UTF-16-based charge, not a provider token estimate.
    let private fieldCharge valueCharge =
        sumCharge [ decimalLength valueCharge; 1L; valueCharge ]

    let private fieldsCharge valueCharges =
        valueCharges |> Seq.map fieldCharge |> sumCharge

    let private optionalCharge =
        function
        | None -> fieldsCharge [ int64 "none".Length ]
        | Some valueCharge -> fieldsCharge [ int64 "some".Length; valueCharge ]

    let private contentCharge =
        function
        | Text text -> fieldsCharge [ int64 "text".Length; int64 text.Length ]
        | Image blob ->
            if blob.byteLength <= 0L then
                aboveMaximumBudget
            else
                let metadata =
                    fieldsCharge
                        [ int64 "image".Length
                          int64 blob.hash.Length
                          int64 blob.mediaType.Length
                          decimalLength blob.byteLength ]

                // A conservative native-image charge: fixed request structure plus base64-scale payload.
                let payload =
                    if blob.byteLength > (aboveMaximumBudget - 4096L) / 4L then
                        aboveMaximumBudget
                    else
                        4096L + blob.byteLength * 4L

                addCharge metadata payload
        | Referenced reference ->
            fieldsCharge
                [ int64 "referenced".Length
                  int64 (ContentRef.render reference).Length
                  int64 reference.blob.hash.Length
                  int64 reference.blob.mediaType.Length
                  decimalLength reference.blob.byteLength ]

    let partsCharge parts =
        parts |> Seq.map contentCharge |> sumCharge

    let private outcomeCharge outcome =
        fieldsCharge [ int64 "outcome".Length; outcome |> ToolOutcome.project |> partsCharge ]

    let private messagePartCharge =
        function
        | MessagePart.Content part -> fieldsCharge [ int64 "content".Length; contentCharge part ]
        | MessagePart.ToolCall call ->
            let (ToolCallId(SemanticSeq sequence, index)) = call.id
            let (ToolName name) = call.contract.name
            let (Digest digest) = call.contract.contractDigest
            let (ToolArgs args) = call.args

            fieldsCharge
                [ int64 "call".Length
                  decimalLength sequence
                  decimalLength (int64 index)
                  int64 name.Length
                  int64 digest.Length
                  int64 args.Length ]
        | MessagePart.ToolResult(ToolCallId(SemanticSeq sequence, index), outcome) ->
            fieldsCharge
                [ int64 "result".Length
                  decimalLength sequence
                  decimalLength (int64 index)
                  outcomeCharge outcome ]

    let private messageChargeWithArtifactUnits artifactUnits message =
        let sourceCharge =
            message.source
            |> Option.map (fun (SemanticSeq sequence) -> decimalLength sequence)
            |> optionalCharge

        let roleCharge =
            match message.role with
            | User(Principal principal) -> fieldsCharge [ int64 "user".Length; int64 principal.Length ]
            | Agent -> fieldsCharge [ int64 "agent".Length ]
            | Tool -> fieldsCharge [ int64 "tool".Length ]

        let contentCharge = message.content |> Seq.map messagePartCharge |> sumCharge

        let artifactCharge = artifactUnits |> optionalCharge

        fieldsCharge [ sourceCharge; roleCharge; contentCharge; artifactCharge ]

    let messageCharge message =
        message
        |> messageChargeWithArtifactUnits (message.artifact |> Option.map (String.length >> int64))

    let messagesCharge messages =
        messages |> Seq.map messageCharge |> sumCharge

    let private catalogCharge catalog =
        catalog.tools
        |> Seq.map (fun tool ->
            let (ToolName name) = tool.tool
            let (Digest digest) = tool.contract.contractDigest

            fieldsCharge
                [ int64 name.Length
                  int64 digest.Length
                  int64 tool.description.Length
                  (tool.schema |> Option.map (String.length >> int64) |> optionalCharge) ])
        |> sumCharge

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

    let private elisionBefore systemCharge (SemanticSeq firstKept) =
        let cut =
            { first = SemanticSeq 1L
              last = SemanticSeq(firstKept - 1L) }

        cut, addCharge systemCharge (partsCharge (elisionParts cut))

    let systemParts prompt =
        prompt.system
        @ (prompt.elision |> Option.map elisionParts |> Option.defaultValue [])

    // The frame total is a plain sum of its three parts. Only leaf values carry the length-prefixed charge; prefixing
    // the aggregates too would make budget arithmetic self-referential (the charge of the total depends on the digits
    // of the total) and force an inverse search, for no gain — the budget is a heuristic envelope, not a wire format.
    let private frameChargeFrom systemCharge recentCharge catalogCharge =
        sumCharge [ systemCharge; recentCharge; catalogCharge ]

    let frameCharge prompt =
        frameChargeFrom (partsCharge (systemParts prompt)) (messagesCharge prompt.recent) (catalogCharge prompt.catalog)

    type FrameDraft =
        private
            { systemParts: ContentPart list
              elisionCut: ElisionCut option
              messages: Message list
              toolCatalog: ToolCatalogView
              semanticHead: SemanticSeq
              systemCharge: int64
              catalogCharge: int64 }

    type private SemanticGroup =
        { first: SemanticSeq
          messages: Message list
          charge: int64
          replyLed: bool }

    type private HistoryGroup =
        { first: SemanticSeq
          messagesNewestFirst: Message list
          charge: int64
          replyLed: bool }

    type HistoryWindow =
        private
            { budgetCodeUnits: int64
              groupsNewestFirst: HistoryGroup list
              recentCharge: int64
              semanticHead: SemanticSeq }

    type FrameProjection =
        private
            { systemParts: ContentPart list
              groups: SemanticGroup array
              messages: Message list
              toolCatalog: ToolCatalogView
              semanticHead: SemanticSeq
              systemCharge: int64
              baseElisionCut: ElisionCut option
              baseSystemCharge: int64
              recentCharge: int64
              catalogCharge: int64 }

    // Runtime can materialize only the newest artifact payloads that fit the frame's aggregate envelope. The first
    // payload outside that window remains as a length-only cutoff: Core charges it exactly while choosing a complete
    // suffix, but can never render a frame that would require an unavailable payload.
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

        let withCutoff source codeUnits window =
            let (SemanticSeq sequence) = source

            if sequence < 1L then
                invalidArg (nameof source) "an artifact cutoff source must be positive"

            if codeUnits < 0L || codeUnits > int64 System.Int32.MaxValue then
                invalidArg (nameof codeUnits) "artifact cutoff code units are outside the supported frame envelope"

            if Map.containsKey source window.materialized then
                invalidArg (nameof source) "an artifact cutoff cannot also be materialized"

            { window with
                cutoff = Some(source, codeUnits) }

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
            { budgetCodeUnits = int64 (max 0 budget.codeUnits)
              groupsNewestFirst = []
              recentCharge = 0L
              semanticHead = SemanticSeq 0L }

        // A frame can contain only a newest complete-group suffix. Once adding the next older group exceeds the whole
        // frame budget, that group and every predecessor can never re-enter a later frame.
        let private retainNewest budgetCodeUnits groupsNewestFirst =
            match groupsNewestFirst with
            | [] -> [], 0L
            | newest :: older ->
                let rec take charge keptReversed =
                    function
                    | [] -> List.rev keptReversed, charge
                    | group :: tail ->
                        let nextCharge = addCharge charge group.charge

                        if nextCharge > budgetCodeUnits then
                            List.rev keptReversed, charge
                        else
                            take nextCharge (group :: keptReversed) tail

                take newest.charge [ newest ] older

        let append event (window: HistoryWindow) =
            let (SemanticSeq head) = window.semanticHead
            let source = SemanticSeq(head + 1L)
            let message = projectEventAt source event
            let messageChargeValue = messageCharge message

            let groupsNewestFirst =
                match event, window.groupsNewestFirst with
                | ToolResolved _, newest :: older when newest.replyLed ->
                    { newest with
                        messagesNewestFirst = message :: newest.messagesNewestFirst
                        charge = addCharge newest.charge messageChargeValue }
                    :: older
                | _ ->
                    { first = source
                      messagesNewestFirst = [ message ]
                      charge = messageChargeValue
                      replyLed =
                        match event with
                        | Reply _ -> true
                        | Input _
                        | ToolResolved _ -> false }
                    :: window.groupsNewestFirst

            let retained, retainedCharge = retainNewest window.budgetCodeUnits groupsNewestFirst

            { window with
                groupsNewestFirst = retained
                recentCharge = retainedCharge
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
          charge = messagesCharge messages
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
        systemCharge
        (catalog: ToolCatalogView)
        catalogChargeValue
        (window: HistoryWindow)
        =
        let groups =
            window.groupsNewestFirst
            |> List.rev
            |> List.map (fun retained ->
                { first = retained.first
                  messages = List.rev retained.messagesNewestFirst
                  charge = retained.charge
                  replyLed = retained.replyLed })
            |> List.toArray

        let messages = groups |> Array.toList |> List.collect _.messages

        let baseElisionCut, baseSystemCharge =
            match Array.tryHead groups with
            | Some firstGroup when firstGroup.first > SemanticSeq 1L ->
                let cut, framedSystemCharge = elisionBefore systemCharge firstGroup.first
                Some cut, framedSystemCharge
            | Some _
            | None -> None, systemCharge

        { systemParts = system
          groups = groups
          messages = messages
          toolCatalog = catalog
          semanticHead = window.semanticHead
          systemCharge = systemCharge
          baseElisionCut = baseElisionCut
          baseSystemCharge = baseSystemCharge
          recentCharge = window.recentCharge
          catalogCharge = catalogChargeValue }

    let private mandatoryMaterial (genesis: Genesis) (standing: StandingMaterial) (catalog: ToolCatalogView) =
        let system = frameSystem genesis standing
        let systemCharge = partsCharge system
        let catalogChargeValue = catalogCharge catalog
        system, systemCharge, catalogChargeValue

    let private prepareLazy
        (budgetCodeUnits: int64)
        (genesis: Genesis)
        (standing: StandingMaterial)
        (catalog: ToolCatalogView)
        (window: unit -> HistoryWindow)
        : Result<FrameProjection, FrameOverflow> =
        let system, systemCharge, catalogChargeValue =
            mandatoryMaterial genesis standing catalog

        let mandatory = frameChargeFrom systemCharge 0 catalogChargeValue

        if mandatory > budgetCodeUnits then
            Error
                { budgetCodeUnits = budgetCodeUnits
                  requiredCodeUnits = mandatory }
        else
            Ok(prepareFrom system systemCharge catalog catalogChargeValue (window ()))

    let prepareWindow genesis standing catalog (window: HistoryWindow) =
        prepareLazy window.budgetCodeUnits genesis standing catalog (fun () -> window)

    let private prepareEvents budget genesis standing catalog events =
        let budgetCodeUnits = int64 (max 0 budget.codeUnits)

        prepareLazy budgetCodeUnits genesis standing catalog (fun () -> HistoryWindow.ofEvents budget events)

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

        let baseElisionCut, baseSystemCharge =
            match Array.tryHead groups with
            | Some firstGroup when firstGroup.first > SemanticSeq 1L ->
                let cut, framedSystemCharge = elisionBefore projection.systemCharge firstGroup.first
                Some cut, framedSystemCharge
            | Some _
            | None -> None, projection.systemCharge

        { projection with
            groups = groups
            messages = messages
            semanticHead = semanticHead
            baseElisionCut = baseElisionCut
            baseSystemCharge = baseSystemCharge
            recentCharge = messagesCharge messages }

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

                let charge =
                    messages
                    |> Seq.map (fun message ->
                        match artifacts.cutoff, message.source with
                        | Some(cutoffSource, codeUnits), Some source when source = cutoffSource ->
                            if message.artifact.IsSome then
                                invalidOp "artifact cutoff payload was also materialized"

                            messageChargeWithArtifactUnits (Some codeUnits) message
                        | _ -> messageCharge message)
                    |> sumCharge

                { group with
                    messages = messages
                    charge = charge })

        let projected = withProjectedGroups projection.semanticHead groups projection

        { projected with
            recentCharge = groups |> Seq.map _.charge |> sumCharge }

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
                                charge = messagesCharge mergedMessages }

                        List.rev olderReversed @ (merged :: remaining) |> List.toArray
                | _ -> Array.append projection.groups (List.toArray extraGroups)

            withProjectedGroups (SemanticSeq(head + int64 extra.Length)) groups projection

    let draftPrepared (budget: FrameBudget) (projection: FrameProjection) : Result<FrameDraft, FrameOverflow> =
        let budgetCodeUnits = int64 (max 0 budget.codeUnits)

        let mandatory = frameChargeFrom projection.systemCharge 0 projection.catalogCharge

        let frameDraft recent elision framedSystemCharge =
            { systemParts = projection.systemParts
              elisionCut = elision
              messages = recent
              toolCatalog = projection.toolCatalog
              semanticHead = projection.semanticHead
              systemCharge = framedSystemCharge
              catalogCharge = projection.catalogCharge }

        if mandatory > budgetCodeUnits then
            Error
                { budgetCodeUnits = budgetCodeUnits
                  requiredCodeUnits = mandatory }
        else
            let fullCharge =
                frameChargeFrom projection.baseSystemCharge projection.recentCharge projection.catalogCharge

            if fullCharge <= budgetCodeUnits then
                Ok(frameDraft projection.messages projection.baseElisionCut projection.baseSystemCharge)
            else
                let groups = projection.groups
                let mutable index = groups.Length - 1
                let mutable suffixCharge = 0L
                let mutable best: (int * ElisionCut * int64) option = None

                let mutable minimumClosed = if groups.Length = 1 then Some fullCharge else None

                while index >= 0 do
                    let group = groups.[index]
                    suffixCharge <- addCharge suffixCharge group.charge

                    if index > 0 then
                        let cut, framedSystemCharge = elisionBefore projection.systemCharge group.first

                        let required =
                            frameChargeFrom framedSystemCharge suffixCharge projection.catalogCharge

                        if minimumClosed.IsNone then
                            minimumClosed <- Some required

                        if required <= budgetCodeUnits then
                            best <- Some(index, cut, framedSystemCharge)

                    index <- index - 1

                match best with
                | Some(start, cut, framedSystemCharge) ->
                    let recent = groups.[start..] |> Array.toList |> List.collect _.messages
                    Ok(frameDraft recent (Some cut) framedSystemCharge)
                | None ->
                    Error
                        { budgetCodeUnits = budgetCodeUnits
                          requiredCodeUnits = minimumClosed |> Option.defaultValue aboveMaximumBudget }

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
        |> Result.bind (draftPrepared { codeUnits = int window.budgetCodeUnits })

    let assemble budget genesis standing catalog events =
        match draft budget genesis standing catalog events with
        | Ok frame -> Fit(finalize frame)
        | Error overflow -> Overflow overflow

    let assembleWindow genesis standing catalog window =
        match draftWindow genesis standing catalog window with
        | Ok frame -> Fit(finalize frame)
        | Error overflow -> Overflow overflow
