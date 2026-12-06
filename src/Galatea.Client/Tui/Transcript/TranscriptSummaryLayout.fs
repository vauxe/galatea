namespace Galatea.Tui

open type TokenKind

open System
open System.Globalization
open Galatea.Terminal

module internal TranscriptSummaryLayout =
    let private summarySeparator = " · "

    type private SummaryPart =
        {
            role: SummaryRole
            text: string
            start: int
        }

    type private SummarySpec =
        {
            text: string
            copyText: string
            sourceStart: int
            sourceEnd: int
        }

    let private model (entry: TranscriptEntry) =
        let described = entry.summary.parts

        let mutable offset = 0

        let parts =
            described
            |> List.filter (fun (_, text) -> text <> "")
            |> List.map (fun (role, text) ->
                let part =
                    {
                        role = role
                        text = text
                        start = offset
                    }

                offset <- offset + text.Length + summarySeparator.Length
                part)

        parts, (parts |> List.map _.text |> String.concat summarySeparator)

    let summarySource (entry: TranscriptEntry) = model entry |> snd

    let summaryStatus (entry: TranscriptEntry) =
        let parts, _ = model entry

        parts
        |> List.tryFind (fun part -> part.role = StatusPart)
        |> Option.map (fun part -> part.start, part.start + part.text.Length, part.text)

    let private elements (part: SummaryPart) =
        let enumerator = StringInfo.GetTextElementEnumerator part.text

        [
            while enumerator.MoveNext() do
                let start = enumerator.ElementIndex
                let text = enumerator.GetTextElement()

                yield
                    {
                        text = text
                        copyText = text
                        sourceStart = part.start + start
                        sourceEnd = part.start + start + text.Length
                    }
        ]

    let private specWidth specs =
        specs |> List.sumBy (fun spec -> TextWidth.measure spec.text)

    let private omission =
        let marker = "…"

        [
            for character in marker do
                yield
                    {
                        text = string<char> character
                        copyText = ""
                        sourceStart = -1
                        sourceEnd = -1
                    }
        ]

    let private takeWidth width specs =
        let rec take remaining kept =
            function
            | spec :: rest when TextWidth.measure spec.text <= remaining ->
                take (remaining - TextWidth.measure spec.text) (spec :: kept) rest
            | _ -> List.rev kept

        take width [] specs

    let private clipSpecs width keepEnd specs =
        let width = max 0 width
        let fullWidth = specWidth specs
        let omission = omission
        let omissionWidth = specWidth omission

        if width = 0 then
            []
        elif fullWidth <= width then
            specs
        elif width <= omissionWidth then
            omission
        else
            let retained =
                (if keepEnd then List.rev specs else specs)
                |> takeWidth (width - omissionWidth)
                |> fun values -> if keepEnd then List.rev values else values

            let retained =
                if keepEnd then
                    retained |> List.skipWhile (fun spec -> String.IsNullOrWhiteSpace spec.text)
                else
                    retained
                    |> List.rev
                    |> List.skipWhile (fun spec -> String.IsNullOrWhiteSpace spec.text)
                    |> List.rev

            if keepEnd then omission @ retained else retained @ omission

    let private separatorSpecs (next: SummaryPart) =
        let start = next.start - summarySeparator.Length

        [
            {
                text = " "
                copyText = " "
                sourceStart = start
                sourceEnd = start + 1
            }
            {
                text = "·"
                copyText = "·"
                sourceStart = start + 1
                sourceEnd = start + 2
            }
            {
                text = " "
                copyText = " "
                sourceStart = start + 2
                sourceEnd = start + 3
            }
        ]

    let private tabularGap (next: SummaryPart) totalSpaces =
        let start = next.start - summarySeparator.Length
        let sepCopy = summarySeparator
        let spaces = max 1 totalSpaces

        [
            yield
                {
                    text = " "
                    copyText = sepCopy
                    sourceStart = start
                    sourceEnd = start + summarySeparator.Length
                }
            for _ = 2 to spaces do
                yield
                    {
                        text = " "
                        copyText = ""
                        sourceStart = -1
                        sourceEnd = -1
                    }
        ]

    let private joinParts (rendered: (SummaryPart * SummarySpec list) list) =
        let nonempty = rendered |> List.filter (fun (_, specs) -> not specs.IsEmpty)

        nonempty
        |> List.mapi (fun index (part, specs) -> if index = 0 then specs else separatorSpecs part @ specs)
        |> List.concat

    let private widthWithMarker marker rendered =
        TextWidth.measure marker + specWidth (joinParts rendered)

    let private find role parts =
        parts |> List.tryFind (fun part -> part.role = role)

    let private fitTool width marker parts =
        let separatorWidth = TextWidth.measure summarySeparator

        let status = find StatusPart parts
        let action = find ActionPart parts

        let content =
            [ SubjectPart; OutcomePart ] |> List.choose (fun role -> find role parts)

        let fittedStatus =
            status
            |> Option.map (fun part -> part, clipSpecs (width - TextWidth.measure marker) false (elements part))

        let actionBudget =
            width
            - widthWithMarker marker (Option.toList fittedStatus)
            - (if status.IsSome && action.IsSome then separatorWidth else 0)

        let fixedParts =
            [
                yield! fittedStatus |> Option.toList
                yield!
                    action
                    |> Option.map (fun part -> part, clipSpecs actionBudget false (elements part))
                    |> Option.toList
            ]
            |> List.filter (fun (_, specs) -> not specs.IsEmpty)

        let contentSeparators =
            if fixedParts.IsEmpty then
                max 0 (content.Length - 1)
            else
                content.Length

        let available =
            max 0 (width - widthWithMarker marker fixedParts - contentSeparators * separatorWidth)

        let fittedContent =
            match content with
            | [ part ] ->
                [
                    part, clipSpecs available (part.text.Contains('/') || part.text.Contains('\\')) (elements part)
                ]
            | [ subject; outcome ] ->
                let subjectWidth = TextWidth.measure subject.text
                let outcomeWidth = TextWidth.measure outcome.text
                let firstWidth = min subjectWidth (available / 2)
                let secondWidth = min outcomeWidth (available - firstWidth)
                let firstWidth = min subjectWidth (available - secondWidth)

                [
                    subject,
                    clipSpecs firstWidth (subject.text.Contains('/') || subject.text.Contains('\\')) (elements subject)
                    outcome, clipSpecs secondWidth false (elements outcome)
                ]
            | _ -> []

        let rendered =
            fixedParts
            @ (fittedContent |> List.filter (fun (_, specs) -> not specs.IsEmpty))

        let rendered =
            if rendered.IsEmpty then
                parts
                |> List.tryHead
                |> Option.map (fun part -> [ part, clipSpecs (width - TextWidth.measure marker) false (elements part) ])
                |> Option.defaultValue []
            else
                rendered

        let avail = max 0 (width - TextWidth.measure marker)

        let tabularSpecs =
            if avail >= 56 && status.IsNone then
                match rendered with
                | [ (actionPart, actionSpecs); (subjectPart, subjectSpecs); (outcomePart, outcomeSpecs) ] when
                    actionPart.role = ActionPart
                    && subjectPart.role = SubjectPart
                    && outcomePart.role = OutcomePart
                    ->
                    let actionWidth = specWidth actionSpecs
                    let outcomeWidth = specWidth outcomeSpecs
                    let subjectStartCol = max 12 (actionWidth + 2)
                    let maxSubjectWidth = avail - subjectStartCol - 2 - outcomeWidth

                    if maxSubjectWidth >= 8 then
                        let fittedSubject =
                            if specWidth subjectSpecs <= maxSubjectWidth then
                                subjectSpecs
                            else
                                clipSpecs
                                    maxSubjectWidth
                                    (subjectPart.text.Contains('/') || subjectPart.text.Contains('\\'))
                                    (elements subjectPart)

                        let gap1 = subjectStartCol - actionWidth
                        let gap2 = avail - subjectStartCol - specWidth fittedSubject - outcomeWidth

                        Some(
                            actionSpecs
                            @ tabularGap subjectPart gap1
                            @ fittedSubject
                            @ tabularGap outcomePart gap2
                            @ outcomeSpecs
                        )
                    else
                        None
                | [ (actionPart, actionSpecs); (secondPart, secondSpecs) ] when actionPart.role = ActionPart ->
                    let actionWidth = specWidth actionSpecs
                    let secondWidth = specWidth secondSpecs

                    match secondPart.role with
                    | OutcomePart ->
                        let gap = avail - actionWidth - secondWidth

                        if gap >= 2 then
                            Some(actionSpecs @ tabularGap secondPart gap @ secondSpecs)
                        else
                            None
                    | SubjectPart ->
                        let subjectStartCol = max 12 (actionWidth + 2)

                        if subjectStartCol + secondWidth <= avail then
                            Some(
                                actionSpecs
                                @ tabularGap secondPart (subjectStartCol - actionWidth)
                                @ secondSpecs
                            )
                        else
                            None
                    | _ -> None
                | _ -> None
            else
                None

        tabularSpecs
        |> Option.defaultWith (fun () -> joinParts rendered)
        |> clipSpecs avail false

    let summaryGlyphs width marker (entry: TranscriptEntry) =
        let parts, _ = model entry
        let width = max 0 width

        let specs =
            if entry.kind = Tool && entry.expanded then
                parts |> List.map (fun part -> part, elements part) |> joinParts
            elif parts |> List.exists (fun part -> part.role = ActionPart) then
                fitTool width marker parts
            elif entry.kind = Tool || entry.kind = Reasoning then
                let budget = width - TextWidth.measure marker
                let parts = parts |> List.map (fun part -> part, elements part)
                let all = joinParts parts

                match parts |> List.tryFind (fun (part, _) -> part.role = StatusPart) with
                | Some(status, badge) when specWidth all > budget ->
                    let remaining = budget - specWidth badge - TextWidth.measure summarySeparator

                    if remaining > 0 then
                        parts
                        |> List.map (fun (part, specs) ->
                            part,
                            (if part.role = StatusPart then
                                 specs
                             else
                                 clipSpecs remaining false specs))
                        |> joinParts
                        |> clipSpecs budget false
                    else
                        clipSpecs budget false (elements status)
                | _ -> clipSpecs budget false all
            else
                parts |> List.map (fun part -> part, elements part) |> joinParts

        specs
        |> List.map (fun spec ->
            let text =
                if spec.text |> Seq.exists Char.IsControl then
                    "�"
                else
                    spec.text

            let measured = TextWidth.measure text

            {
                text = if measured = 0 then " " else text
                copyText =
                    if spec.sourceStart < 0 then ""
                    elif spec.text |> Seq.exists Char.IsControl then text
                    else spec.copyText
                width = max 1 measured
                sourceStart = spec.sourceStart
                sourceEnd = spec.sourceEnd
                emphasis =
                    if
                        parts
                        |> List.exists (fun part ->
                            (part.role = ActionPart || part.role = StatusPart)
                            && spec.sourceStart >= part.start
                            && spec.sourceEnd <= part.start + part.text.Length)
                    then
                        InlineStyle.Strong
                    else
                        InlineStyle.None
                token = Plain
                role = CellRole.Source
                link = ""
            })
        |> List.toArray
