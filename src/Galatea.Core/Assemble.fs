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

    let private contentLength =
        function
        | Text text -> text.Length
        | Image blob ->
            if blob.byteLength <= 0L then
                System.Int32.MaxValue
            else
                let fixedCost = 4096L + int64 blob.mediaType.Length
                let maxBytes = max 0L ((int64 System.Int32.MaxValue - fixedCost) / 4L)
                let boundedBytes = min blob.byteLength maxBytes

                int (min (int64 System.Int32.MaxValue) (fixedCost + boundedBytes * 4L))

    let partsLength parts =
        parts |> Seq.map contentLength |> sumLength

    let private outcomeLength outcome =
        ToolOutcome.project outcome |> partsLength

    let private messagePartLength =
        function
        | MessagePart.Content part -> contentLength part
        | MessagePart.ToolCall(_, contract, ToolArgs args) ->
            let (ToolName name) = contract.name
            let (Digest digest) = contract.contractDigest
            sumLength [ name.Length; digest.Length; args.Length ]
        | MessagePart.ToolResult(_, outcome) -> outcomeLength outcome

    let messageLength message =
        addLength
            (message.content |> Seq.map messagePartLength |> sumLength)
            (message.artifact |> Option.map String.length |> Option.defaultValue 0)

    let messagesLength messages =
        messages |> Seq.map messageLength |> sumLength

    let private catalogLength catalog =
        catalog.tools
        |> Seq.map (fun tool ->
            let (ToolName name) = tool.tool
            let (Digest digest) = tool.contract.contractDigest

            sumLength
                [ name.Length
                  digest.Length
                  tool.description.Length
                  (tool.schema |> Option.map String.length |> Option.defaultValue 0) ])
        |> sumLength

    let inputChars prompt =
        sumLength
            [ partsLength prompt.system
              messagesLength prompt.recent
              catalogLength prompt.catalog ]

    let private frame label parts =
        match parts with
        | [] -> []
        | content -> Text(label + "\n") :: content @ [ Text "\n\n" ]

    let frameSystem (genesis: Genesis) =
        frame "Constitution — seeded required context:" genesis.constitution
        @ frame "Pinned — model-authored, furnished every model call:" genesis.pinned

    let private project events =
        events
        |> List.mapi (fun index event -> SemanticSeq(int64 index + 1L), event)
        |> List.map (fun (source, event) ->
            match event with
            | Input(_, principal, parts) ->
                { source = Some source
                  role = User principal
                  content = parts |> List.map MessagePart.Content
                  artifact = None }
            | Reply(_, parts) ->
                let content =
                    parts
                    |> List.map (function
                        | ReplyPart.Content part -> MessagePart.Content part
                        | ReplyPart.ToolCall(id, contract, args) -> MessagePart.ToolCall(id, contract, args))

                { source = Some source
                  role = Agent
                  content = content
                  artifact = None }
            | ToolResolved(id, outcome) ->
                { source = Some source
                  role = Tool
                  content = [ MessagePart.ToolResult(id, outcome) ]
                  artifact = None })

    let private elisionMessage =
        { source = None
          role = User(Principal "substrate")
          content = [ MessagePart.Content(Text "[older semantic history elided; use recall]") ]
          artifact = None }

    let private newestClosedSuffix budget messages =
        let source = List.toArray messages
        let mutable index = source.Length - 1
        let mutable used = 0
        let mutable calls = Set.empty<ToolCallId>
        let mutable results = Set.empty<ToolCallId>
        let mutable bestStart = None
        let mutable minimumClosed = None

        while index >= 0 do
            let message = source.[index]
            used <- addLength used (messageLength message)

            for part in message.content do
                match part with
                | MessagePart.ToolCall(id, _, _) -> calls <- Set.add id calls
                | MessagePart.ToolResult(id, _) -> results <- Set.add id results
                | MessagePart.Content _ -> ()

            if calls = results then
                if minimumClosed.IsNone then
                    minimumClosed <- Some used

                if used <= budget then
                    bestStart <- Some index

            index <- index - 1

        let kept = bestStart |> Option.map (fun start -> source.[start..] |> Array.toList)

        kept, (minimumClosed |> Option.defaultValue used)

    let private canonicalContent =
        function
        | Text text -> Canonical.fields [ "text"; text ]
        | Image blob ->
            Canonical.fields
                [ "image"
                  blob.hash
                  blob.mediaType
                  blob.byteLength.ToString(System.Globalization.CultureInfo.InvariantCulture) ]

    let private canonicalMessagePart =
        function
        | MessagePart.Content part -> canonicalContent part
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
            let rendered =
                ToolOutcome.project outcome |> List.map canonicalContent |> Canonical.fields

            Canonical.fields
                [ "result"
                  sequence.ToString(System.Globalization.CultureInfo.InvariantCulture)
                  index.ToString(System.Globalization.CultureInfo.InvariantCulture)
                  rendered ]

    let private digestPrompt prompt =
        let (CatalogRevision catalogRevision) = prompt.catalog.revision

        let system = prompt.system |> List.map canonicalContent |> Canonical.fields

        let recent =
            prompt.recent
            |> List.map (fun message ->
                let source =
                    message.source
                    |> Option.map (fun (SemanticSeq sequence) -> sprintf "%d" sequence)
                    |> Option.defaultValue "metadata"

                let role =
                    match message.role with
                    | User(Principal principal) -> "user:" + principal
                    | Agent -> "agent"
                    | Tool -> "tool"

                Canonical.fields
                    [ source
                      role
                      (message.content |> List.map canonicalMessagePart |> Canonical.fields)
                      Canonical.optional message.artifact ])
            |> Canonical.fields

        let material = Canonical.fields [ system; recent; catalogRevision ]

        SHA256.HashData(Encoding.UTF8.GetBytes material)
        |> Array.map (fun value -> value.ToString "x2")
        |> String.concat ""
        |> Digest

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
            { enriched with
                frameDigest = digestPrompt enriched }
        else
            // Provider artifacts are operational continuation aids, not semantic
            // authority. If they do not fit the admitted view, omit them.
            prompt

    let assemble (budget: FrameBudget) (genesis: Genesis) (catalog: ToolCatalogView) (events: Event list) : Assembly =
        let budgetChars = max 0 budget.chars
        let system = frameSystem genesis
        let projected = project events
        let mandatory = addLength (partsLength system) (catalogLength catalog)

        if mandatory > budgetChars then
            Overflow
                { budgetChars = budgetChars
                  requiredChars = mandatory }
        else
            let available = budgetChars - mandatory

            let recent =
                if messagesLength projected <= available then
                    Some projected
                else
                    let remaining = available - messageLength elisionMessage

                    if remaining < 0 then
                        None
                    else
                        match newestClosedSuffix remaining projected with
                        | Some kept, _ when not (List.isEmpty kept) -> Some(elisionMessage :: kept)
                        | _ -> None

            match recent with
            | None ->
                let _, minimumClosed = newestClosedSuffix 0 projected

                Overflow
                    { budgetChars = budgetChars
                      requiredChars = sumLength [ mandatory; messageLength elisionMessage; minimumClosed ] }
            | Some recent ->
                let basedOn =
                    recent
                    |> List.choose _.source
                    |> List.map sequenceValue
                    |> function
                        | [] -> 0L
                        | values -> List.max values
                    |> SemanticSeq

                let prompt =
                    { system = system
                      recent = recent
                      catalog = catalog
                      basedOn = basedOn
                      frameDigest = Digest "" }

                Fit
                    { prompt with
                        frameDigest = digestPrompt prompt }
