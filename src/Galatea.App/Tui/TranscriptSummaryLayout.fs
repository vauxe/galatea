namespace Galatea.Tui

open System
open System.Globalization
open Galatea.Terminal

module internal TranscriptSummaryLayout =
    let private summarySeparator = " · "

    type private SummaryPart =
        { role: SummaryRole
          text: string
          start: int }

    type private SummarySpec =
        { text: string
          copyText: string
          sourceStart: int
          sourceEnd: int }

    let private model (entry: TranscriptEntry) =
        let described = entry.summary.parts

        let mutable offset = 0

        let parts =
            described
            |> List.filter (fun (_, text) -> text <> "")
            |> List.map (fun (role, text) ->
                let part =
                    { role = role
                      text = text
                      start = offset }

                offset <- offset + text.Length + summarySeparator.Length
                part)

        parts, (parts |> List.map _.text |> String.concat summarySeparator)

    let summarySource (entry: TranscriptEntry) = model entry |> snd

    let summaryStatusRange (entry: TranscriptEntry) =
        let parts, _ = model entry

        parts
        |> List.tryFind (fun part -> part.role = StatusPart)
        |> Option.map (fun part -> part.start, part.start + part.text.Length)

    let private elements (part: SummaryPart) =
        let enumerator = StringInfo.GetTextElementEnumerator part.text

        [ while enumerator.MoveNext() do
              let start = enumerator.ElementIndex
              let text = enumerator.GetTextElement()

              yield
                  { text = text
                    copyText = text
                    sourceStart = part.start + start
                    sourceEnd = part.start + start + text.Length } ]

    let private specWidth specs =
        specs |> List.sumBy (fun spec -> TextWidth.measure spec.text)

    let private omission simpleSymbols =
        let marker = if simpleSymbols then "..." else "…"

        [ for character in marker do
              yield
                  { text = string<char> character
                    copyText = ""
                    sourceStart = -1
                    sourceEnd = -1 } ]

    let private takeWidth width specs =
        let rec take remaining kept =
            function
            | spec :: rest when TextWidth.measure spec.text <= remaining ->
                take (remaining - TextWidth.measure spec.text) (spec :: kept) rest
            | _ -> List.rev kept

        take width [] specs

    let private clipSpecs simpleSymbols width keepEnd specs =
        let width = max 0 width
        let fullWidth = specWidth specs
        let omission = omission simpleSymbols
        let omissionWidth = specWidth omission

        if width = 0 then
            []
        elif fullWidth <= width then
            specs
        elif width <= omissionWidth then
            if simpleSymbols then
                omission |> List.take width
            else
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

    let private separatorSpecs simpleSymbols (next: SummaryPart) =
        let start = next.start - summarySeparator.Length

        if simpleSymbols then
            [ { text = ";"
                copyText = ";"
                sourceStart = start + 1
                sourceEnd = start + 2 }
              { text = " "
                copyText = " "
                sourceStart = start + 2
                sourceEnd = start + 3 } ]
        else
            [ { text = " "
                copyText = " "
                sourceStart = start
                sourceEnd = start + 1 }
              { text = "·"
                copyText = "·"
                sourceStart = start + 1
                sourceEnd = start + 2 }
              { text = " "
                copyText = " "
                sourceStart = start + 2
                sourceEnd = start + 3 } ]

    let private tabularGap simpleSymbols (next: SummaryPart) totalSpaces =
        let start = next.start - summarySeparator.Length
        let sepCopy = if simpleSymbols then "; " else summarySeparator
        let spaces = max 1 totalSpaces

        [ yield
              { text = " "
                copyText = sepCopy
                sourceStart = start
                sourceEnd = start + summarySeparator.Length }
          for _ = 2 to spaces do
              yield
                  { text = " "
                    copyText = ""
                    sourceStart = -1
                    sourceEnd = -1 } ]

    let private joinParts simpleSymbols (rendered: (SummaryPart * SummarySpec list) list) =
        let nonempty = rendered |> List.filter (fun (_, specs) -> not specs.IsEmpty)

        nonempty
        |> List.mapi (fun index (part, specs) ->
            if index = 0 then
                specs
            else
                separatorSpecs simpleSymbols part @ specs)
        |> List.concat

    let private widthWithMarker marker simpleSymbols rendered =
        TextWidth.measure marker + specWidth (joinParts simpleSymbols rendered)

    let private find role parts =
        parts |> List.tryFind (fun part -> part.role = role)

    let private fitTool simpleSymbols width marker parts =
        let separatorWidth =
            TextWidth.measure (if simpleSymbols then "; " else summarySeparator)

        let status = find StatusPart parts
        let action = find ActionPart parts

        let content =
            [ SubjectPart; OutcomePart ] |> List.choose (fun role -> find role parts)

        let fittedStatus =
            status
            |> Option.map (fun part ->
                part, clipSpecs simpleSymbols (width - TextWidth.measure marker) false (elements part))

        let actionBudget =
            width
            - widthWithMarker marker simpleSymbols (Option.toList fittedStatus)
            - (if status.IsSome && action.IsSome then separatorWidth else 0)

        let fixedParts =
            [ yield! fittedStatus |> Option.toList
              yield!
                  action
                  |> Option.map (fun part -> part, clipSpecs simpleSymbols actionBudget false (elements part))
                  |> Option.toList ]
            |> List.filter (fun (_, specs) -> not specs.IsEmpty)

        let contentSeparators =
            if fixedParts.IsEmpty then
                max 0 (content.Length - 1)
            else
                content.Length

        let available =
            max
                0
                (width
                 - widthWithMarker marker simpleSymbols fixedParts
                 - contentSeparators * separatorWidth)

        let fittedContent =
            match content with
            | [ part ] ->
                [ part,
                  clipSpecs
                      simpleSymbols
                      available
                      (part.text.Contains('/') || part.text.Contains('\\'))
                      (elements part) ]
            | [ subject; outcome ] ->
                let subjectWidth = TextWidth.measure subject.text
                let outcomeWidth = TextWidth.measure outcome.text
                let firstWidth = min subjectWidth (available / 2)
                let secondWidth = min outcomeWidth (available - firstWidth)
                let firstWidth = min subjectWidth (available - secondWidth)

                [ subject,
                  clipSpecs
                      simpleSymbols
                      firstWidth
                      (subject.text.Contains('/') || subject.text.Contains('\\'))
                      (elements subject)
                  outcome, clipSpecs simpleSymbols secondWidth false (elements outcome) ]
            | _ -> []

        let rendered =
            fixedParts
            @ (fittedContent |> List.filter (fun (_, specs) -> not specs.IsEmpty))

        let rendered =
            if rendered.IsEmpty then
                parts
                |> List.tryHead
                |> Option.map (fun part ->
                    [ part, clipSpecs simpleSymbols (width - TextWidth.measure marker) false (elements part) ])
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
                                    simpleSymbols
                                    maxSubjectWidth
                                    (subjectPart.text.Contains('/') || subjectPart.text.Contains('\\'))
                                    (elements subjectPart)

                        let gap1 = subjectStartCol - actionWidth
                        let gap2 = avail - subjectStartCol - specWidth fittedSubject - outcomeWidth

                        Some(
                            actionSpecs
                            @ tabularGap simpleSymbols subjectPart gap1
                            @ fittedSubject
                            @ tabularGap simpleSymbols outcomePart gap2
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
                            Some(actionSpecs @ tabularGap simpleSymbols secondPart gap @ secondSpecs)
                        else
                            None
                    | SubjectPart ->
                        let subjectStartCol = max 12 (actionWidth + 2)

                        if subjectStartCol + secondWidth <= avail then
                            Some(
                                actionSpecs
                                @ tabularGap simpleSymbols secondPart (subjectStartCol - actionWidth)
                                @ secondSpecs
                            )
                        else
                            None
                    | _ -> None
                | _ -> None
            else
                None

        tabularSpecs
        |> Option.defaultWith (fun () -> joinParts simpleSymbols rendered)
        |> clipSpecs simpleSymbols avail false

    let summaryGlyphs simpleSymbols width marker (entry: TranscriptEntry) =
        let parts, _ = model entry

        let specs =
            if parts |> List.exists (fun part -> part.role = ActionPart) then
                fitTool simpleSymbols width marker parts
            else
                parts |> List.map (fun part -> part, elements part) |> joinParts simpleSymbols

        specs
        |> List.map (fun spec ->
            let text =
                if spec.text |> Seq.exists Char.IsControl then
                    "�"
                else
                    spec.text

            { text = text
              copyText =
                if spec.sourceStart < 0 then ""
                elif spec.text |> Seq.exists Char.IsControl then text
                else spec.copyText
              width = max 1 (TextWidth.measure text)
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
              link = "" })
        |> List.toArray
