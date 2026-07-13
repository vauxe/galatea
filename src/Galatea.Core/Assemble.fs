namespace Galatea.Core

open System.Security.Cryptography
open System.Text

module Assemble =

    let private sequenceValue (SemanticSeq sequence) = sequence

    let private addLength left right =
        if left >= System.Int32.MaxValue - right then
            System.Int32.MaxValue
        else
            left + right

    let private sumLength values = values |> Seq.fold addLength 0

    let private decimalLength (value: int64) =
        value.ToString(System.Globalization.CultureInfo.InvariantCulture).Length

    // Charge the same length-prefixed structure used by Canonical.fields without allocating a string of that size.
    // This makes empty roles, sources, containers, and protocol cases visible to the budget instead of treating them
    // as free. It remains a deterministic character measure, not a provider token estimate.
    let private fieldLength valueLength =
        sumLength [ decimalLength (int64 valueLength); 1; valueLength ]

    let private fieldsLength valueLengths =
        valueLengths |> Seq.map fieldLength |> sumLength

    let private optionalLength =
        function
        | None -> fieldsLength [ "none".Length ]
        | Some valueLength -> fieldsLength [ "some".Length; valueLength ]

    let private stageText =
        function
        | AttemptOpened -> "attempt_opened"
        | Dispatched -> "dispatched"
        | ResponseReceived -> "response_received"
        | Cleanup -> "cleanup"

    let private contentLength =
        function
        | Text text -> fieldsLength [ "text".Length; text.Length ]
        | Image blob ->
            if blob.byteLength <= 0L then
                System.Int32.MaxValue
            else
                let metadata =
                    fieldsLength
                        [ "image".Length
                          blob.hash.Length
                          blob.mediaType.Length
                          decimalLength blob.byteLength ]

                // A conservative native-image charge: fixed request structure plus base64-scale payload.
                let maxBytes = max 0L ((int64 System.Int32.MaxValue - int64 metadata - 4096L) / 4L)
                let boundedBytes = min blob.byteLength maxBytes
                addLength metadata (int (4096L + boundedBytes * 4L))
        | Referenced reference ->
            fieldsLength
                [ "referenced".Length
                  (ContentRef.render reference).Length
                  reference.blob.hash.Length
                  reference.blob.mediaType.Length
                  decimalLength reference.blob.byteLength ]

    let partsLength parts =
        parts |> Seq.map contentLength |> sumLength

    let private outcomeLength =
        function
        | Returned returned -> fieldsLength [ "returned".Length; partsLength returned.content ]
        | Refused refusal -> fieldsLength [ "refused".Length; refusal.code.Length; refusal.detail.Length ]
        | Uncertain uncertainty ->
            let evidenceLength =
                uncertainty.evidence |> Option.map (Image >> contentLength) |> optionalLength

            fieldsLength
                [ "uncertain".Length
                  (stageText uncertainty.stage).Length
                  uncertainty.code.Length
                  uncertainty.detail.Length
                  evidenceLength ]

    let private messagePartLength =
        function
        | MessagePart.Content part -> fieldsLength [ "content".Length; contentLength part ]
        | MessagePart.ToolCall(ToolCallId(SemanticSeq sequence, index), contract, ToolArgs args) ->
            let (ToolName name) = contract.name
            let (Digest digest) = contract.contractDigest

            fieldsLength
                [ "call".Length
                  decimalLength sequence
                  decimalLength (int64 index)
                  name.Length
                  digest.Length
                  args.Length ]
        | MessagePart.ToolResult(ToolCallId(SemanticSeq sequence, index), outcome) ->
            fieldsLength
                [ "result".Length
                  decimalLength sequence
                  decimalLength (int64 index)
                  outcomeLength outcome ]

    let messageLength message =
        let sourceLength =
            message.source
            |> Option.map (fun (SemanticSeq sequence) -> decimalLength sequence)
            |> optionalLength

        let roleLength =
            match message.role with
            | User(Principal principal) -> fieldsLength [ "user".Length; principal.Length ]
            | Agent -> fieldsLength [ "agent".Length ]
            | Tool -> fieldsLength [ "tool".Length ]

        let contentLength = message.content |> Seq.map messagePartLength |> sumLength
        let artifactLength = message.artifact |> Option.map String.length |> optionalLength
        fieldsLength [ sourceLength; roleLength; contentLength; artifactLength ]

    let messagesLength messages =
        messages |> Seq.map messageLength |> sumLength

    let private catalogLength catalog =
        catalog.tools
        |> Seq.map (fun tool ->
            let (ToolName name) = tool.tool
            let (Digest digest) = tool.contract.contractDigest

            fieldsLength
                [ name.Length
                  digest.Length
                  tool.description.Length
                  (tool.schema |> Option.map String.length |> optionalLength) ])
        |> sumLength

    let private frame label parts =
        match parts with
        | [] -> []
        | content -> Text(label + "\n") :: content @ [ Text "\n\n" ]

    let frameSystem (genesis: Genesis) (StandingMaterial standing) =
        frame "Constitution — seeded required context:" genesis.constitution
        @ frame "Pinned — model-authored, furnished every model call:" standing

    let private elisionText cut =
        let (SemanticSeq first) = cut.omitted.first
        let (SemanticSeq last) = cut.omitted.last

        sprintf "semantic history seq %d..%d omitted" first last

    let private elisionParts cut =
        frame "Elision — substrate projection metadata:" [ Text(elisionText cut) ]

    let systemParts prompt =
        prompt.system
        @ (prompt.elision |> Option.map elisionParts |> Option.defaultValue [])

    let private inputLength systemLength recentLength catalogLength =
        fieldsLength [ systemLength; recentLength; catalogLength ]

    let inputChars prompt =
        inputLength (partsLength (systemParts prompt)) (messagesLength prompt.recent) (catalogLength prompt.catalog)

    type private SemanticGroup =
        { first: SemanticSeq
          messages: Message list }

    let private projectEvent source =
        function
        | Input(principal, parts) ->
            { source = Some source
              role = User principal
              content = parts |> List.map MessagePart.Content
              artifact = None }
        | Reply parts ->
            let content =
                parts
                |> List.mapFold
                    (fun callIndex part ->
                        match part with
                        | ReplyPart.Content content -> MessagePart.Content content, callIndex
                        | ReplyPart.ToolCall(contract, args) ->
                            MessagePart.ToolCall(ToolCallId(source, callIndex), contract, args), callIndex + 1)
                    0
                |> fst

            { source = Some source
              role = Agent
              content = content
              artifact = None }
        | ToolResolved(id, outcome) ->
            { source = Some source
              role = Tool
              content = [ MessagePart.ToolResult(id, outcome) ]
              artifact = None }

    // Inputs are independently meaningful append-order facts. A reply and the ordered tool outcomes immediately
    // following it form one indivisible group. This boundary is about causal projection, not whether cadence rests.
    let private projectGroups events =
        let indexed =
            events |> List.mapi (fun index event -> SemanticSeq(int64 index + 1L), event)

        let rec takeToolOutcomes collected =
            function
            | (source, (ToolResolved _ as event)) :: tail ->
                takeToolOutcomes (projectEvent source event :: collected) tail
            | remaining -> List.rev collected, remaining

        let rec collect groups =
            function
            | [] -> List.rev groups
            | (source, (Reply _ as event)) :: tail ->
                let outcomes, remaining = takeToolOutcomes [] tail

                collect
                    ({ first = source
                       messages = projectEvent source event :: outcomes }
                     :: groups)
                    remaining
            | (source, event) :: tail ->
                collect
                    ({ first = source
                       messages = [ projectEvent source event ] }
                     :: groups)
                    tail

        collect [] indexed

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

    let private canonicalOutcome =
        function
        | Returned returned ->
            Canonical.fields
                [ "returned"
                  returned.content |> List.map canonicalContent |> Canonical.fields ]
        | Refused refusal -> Canonical.fields [ "refused"; refusal.code; refusal.detail ]
        | Uncertain uncertainty ->
            let evidence =
                uncertainty.evidence
                |> Option.map (Image >> canonicalContent)
                |> Canonical.optional

            Canonical.fields
                [ "uncertain"
                  stageText uncertainty.stage
                  uncertainty.code
                  uncertainty.detail
                  evidence ]

    let private canonicalMessagePart =
        function
        | MessagePart.Content part -> Canonical.fields [ "content"; canonicalContent part ]
        | MessagePart.ToolCall(ToolCallId(SemanticSeq sequence, index), contract, ToolArgs args) ->
            let (ToolName name) = contract.name
            let (Digest digest) = contract.contractDigest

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

    let private digestPrompt (prompt: Prompt) =
        let (CatalogRevision catalogRevision) = prompt.catalog.revision

        let system = prompt.system |> List.map canonicalContent |> Canonical.fields

        let elision =
            prompt.elision
            |> Option.map (fun cut ->
                let (SemanticSeq first) = cut.omitted.first
                let (SemanticSeq last) = cut.omitted.last

                Canonical.fields
                    [ first.ToString(System.Globalization.CultureInfo.InvariantCulture)
                      last.ToString(System.Globalization.CultureInfo.InvariantCulture) ])
            |> Canonical.optional

        let recent =
            prompt.recent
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

        SHA256.HashData(Encoding.UTF8.GetBytes material)
        |> Array.map (fun value -> value.ToString "x2")
        |> String.concat ""
        |> Digest

    let private finish (prompt: Prompt) =
        { prompt with
            frameDigest = digestPrompt prompt }

    let withArtifacts (budget: FrameBudget) (artifacts: Map<SemanticSeq, string>) (prompt: Prompt) =
        let recent =
            prompt.recent
            |> List.map (fun message ->
                match message.source with
                | Some sequence ->
                    { message with
                        artifact = Map.tryFind sequence artifacts }
                | None -> message)

        let enriched =
            { prompt with
                recent = recent
                frameDigest = Digest "" }

        if inputChars enriched <= max 0 budget.chars then
            finish enriched
        else
            // Provider artifacts are operational continuation aids, not semantic authority. If they do not fit the
            // admitted semantic view, omit them.
            prompt

    let assemble
        (budget: FrameBudget)
        (genesis: Genesis)
        (standing: StandingMaterial)
        (catalog: ToolCatalogView)
        (events: Event list)
        : Assembly =
        let budgetChars = max 0 budget.chars
        let system = frameSystem genesis standing
        let groups = projectGroups events
        let projected = groups |> List.collect _.messages
        let head = SemanticSeq(int64 events.Length)
        let systemLength = partsLength system
        let catalogCost = catalogLength catalog
        let mandatory = inputLength systemLength 0 catalogCost

        let prompt recent elision =
            { system = system
              elision = elision
              recent = recent
              catalog = catalog
              basedOn = head
              frameDigest = Digest "" }

        if mandatory > budgetChars then
            Overflow
                { budgetChars = budgetChars
                  requiredChars = mandatory }
        else
            let full = prompt projected None

            if inputChars full <= budgetChars then
                Fit(finish full)
            else
                let groups = List.toArray groups
                let mutable index = groups.Length - 1
                let mutable suffixLength = 0
                let mutable bestStart: int option = None
                let mutable minimumClosed = None

                while index >= 0 do
                    let group = groups.[index]
                    suffixLength <- addLength suffixLength (messagesLength group.messages)

                    if index > 0 then
                        let (SemanticSeq firstKept) = group.first

                        let cut =
                            { omitted =
                                { first = SemanticSeq 1L
                                  last = SemanticSeq(firstKept - 1L) } }

                        let required =
                            inputLength
                                (addLength systemLength (partsLength (elisionParts cut)))
                                suffixLength
                                catalogCost

                        if minimumClosed.IsNone then
                            minimumClosed <- Some required

                        if required <= budgetChars then
                            bestStart <- Some index

                    index <- index - 1

                match bestStart with
                | Some start ->
                    let (SemanticSeq firstKept) = groups.[start].first

                    let cut =
                        { omitted =
                            { first = SemanticSeq 1L
                              last = SemanticSeq(firstKept - 1L) } }

                    let recent = groups.[start..] |> Array.toList |> List.collect _.messages

                    Fit(finish (prompt recent (Some cut)))
                | None ->
                    Overflow
                        { budgetChars = budgetChars
                          requiredChars = minimumClosed |> Option.defaultValue System.Int32.MaxValue }
