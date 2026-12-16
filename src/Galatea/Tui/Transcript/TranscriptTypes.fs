namespace Galatea.Tui

open System
open System.Globalization

[<RequireQualifiedAccess>]
type ItemState =
    | None
    | Complete
    | Running
    | Streaming
    | Sending
    | Unconfirmed
    | Interrupted
    | Failed
    | Refused

    member this.key =
        match this with
        | ItemState.None -> "none"
        | ItemState.Complete -> "complete"
        | ItemState.Running -> "running"
        | ItemState.Streaming -> "streaming"
        | ItemState.Sending -> "sending"
        | ItemState.Unconfirmed -> "unconfirmed"
        | ItemState.Interrupted -> "interrupted"
        | ItemState.Failed -> "failed"
        | ItemState.Refused -> "refused"

type ToolSummary =
    {
        action: string
        subject: string option
        outcome: string option
    }

type TranscriptKind =
    | Message
    | AssistantMessage
    | UserMessage
    | Shell
    | Tool
    | Reasoning
    | Notice
    | PendingQuestion
    | Compacted

    member internal this.IsLiteral =
        match this with
        | UserMessage
        | Shell
        | PendingQuestion -> true
        | Message
        | AssistantMessage
        | Tool
        | Reasoning
        | Notice
        | Compacted -> false

type SummaryRole =
    | StatusPart
    | ActionPart
    | SubjectPart
    | OutcomePart
    | GenericPart

/// Semantic parts precede formatting; punctuation inside a part remains literal.
type TranscriptSummary =
    {
        parts: (SummaryRole * string) list
    }

    member this.text =
        this.parts |> List.map snd |> List.filter ((<>) "") |> String.concat " · "

    member this.mapText transform =
        {
            parts = this.parts |> List.map (fun (role, text) -> role, transform text)
        }

    static member plain text =
        {
            parts = if text = "" then [] else [ GenericPart, text ]
        }

/// The caller owns ordering and stable IDs. Reuse an ID when confirming a stream.
type TranscriptEntry =
    {
        id: string
        kind: TranscriptKind
        summary: TranscriptSummary
        text: string
        readFailed: bool
        state: ItemState
        complete: bool
        expanded: bool
    }

    member this.label = this.summary.text

type TranscriptStatePolicy =
    {
        badge: string option
        active: bool
        needsAttention: bool
    }

module TranscriptPresentation =
    let statePolicy (state: ItemState) =
        match state with
        | ItemState.None
        | ItemState.Complete ->
            {
                badge = None
                active = false
                needsAttention = false
            }
        | ItemState.Running ->
            {
                badge = Some state.key
                active = true
                needsAttention = false
            }
        // Growing output and local delivery labels need no extra status badge.
        | ItemState.Streaming
        | ItemState.Sending ->
            {
                badge = None
                active = true
                needsAttention = false
            }
        | ItemState.Unconfirmed ->
            {
                badge = None
                active = false
                needsAttention = true
            }
        | ItemState.Interrupted
        | ItemState.Failed
        | ItemState.Refused ->
            {
                badge = Some state.key
                active = false
                needsAttention = true
            }

    let isSpinning (entry: TranscriptEntry) =
        (entry.kind = Reasoning || entry.kind = Tool)
        && (entry.state = ItemState.Streaming || entry.state = ItemState.Running)

    let label (label: string) (state: ItemState) =
        {
            parts =
                [
                    if label <> "" then
                        yield GenericPart, label
                    match (statePolicy state).badge with
                    | Some badge -> yield StatusPart, badge
                    | None -> ()
                ]
        }

    let summaryBadge state =
        let policy = statePolicy state

        match policy.badge with
        | Some badge -> Some badge
        | None when policy.needsAttention -> Some state.key
        | None -> None

    let internal excerpt limit (value: string) =
        let normalized = System.Text.StringBuilder()
        let mutable space = false

        for c in value do
            if Char.IsWhiteSpace c || Char.IsControl c then
                space <- normalized.Length > 0
            else
                if space then
                    normalized.Append(' ') |> ignore

                normalized.Append(c) |> ignore
                space <- false

        let singleLine = normalized.ToString()

        if singleLine.Length <= limit then
            singleLine
        else
            let mutable cut = 0
            let mutable fitting = true

            while fitting && cut < limit - 1 do
                let length = StringInfo.GetNextTextElementLength(singleLine.AsSpan(cut))
                fitting <- cut + length <= limit - 1

                if fitting then
                    cut <- cut + length

            String.Concat(singleLine.AsSpan(0, cut).TrimEnd(), "…".AsSpan())

    let awaitingApproval = "Awaiting approval"

    /// A call waiting for the user's permission answer shows that in place of its run state.
    let withApproval (awaiting: bool) (summary: TranscriptSummary) =
        if awaiting then
            {
                parts =
                    (StatusPart, awaitingApproval)
                    :: (summary.parts |> List.filter (fun (role, _) -> role <> StatusPart))
            }
        else
            summary

    /// The header of a tool Call: the host's summary, or the tool name when the host sent none.
    let toolSummary (tool: string) (summary: ToolSummary option) state =
        let action = summary |> Option.map _.action |> Option.defaultValue tool

        let present (value: string option) limit =
            value
            |> Option.map (excerpt limit)
            |> Option.filter (String.IsNullOrWhiteSpace >> not)

        let subject =
            summary
            |> Option.bind (fun value ->
                match value.subject with
                | Some text when text.Contains('/') || text.Contains('\\') -> present value.subject Int32.MaxValue
                | _ -> present value.subject 72)

        let outcome = summary |> Option.bind (fun value -> present value.outcome 100)

        {
            parts =
                [
                    match summaryBadge state with
                    | Some badge -> yield StatusPart, badge
                    | None -> ()
                    yield ActionPart, action
                    match subject with
                    | Some text -> yield SubjectPart, text
                    | None -> ()
                    match outcome with
                    | Some text -> yield OutcomePart, text
                    | None -> ()
                ]
        }


type TextPosition = { entryId: string; offset: int }

[<RequireQualifiedAccess>]
type TranscriptPosition =
    | Text of TextPosition
    | Summary of TextPosition

    member this.EntryId =
        match this with
        | Text position -> position.entryId
        | Summary position -> position.entryId

    member this.Offset =
        match this with
        | Text position
        | Summary position -> position.offset

[<RequireQualifiedAccess>]
type TranscriptRegion =
    | Summary
    | Body

[<Struct; RequireQualifiedAccess>]
type CellRole =
    | Source
    | UserBeam
    | DetailRail
    | DetailSuccess
    | TableSeparator
    | ListMarker
    | QuoteRail of depth: int
    | Disclosure
    | CompactionEmblem

/// One displayed grapheme and its source range.
[<Struct>]
type TranscriptCell =
    {
        role: CellRole
        text: string
        copyText: string
        width: int
        sourceStart: int
        sourceEnd: int
        /// Inline Markdown emphasis shown on this character.
        emphasis: InlineStyle
        /// The lexical role of the character in code; Plain for prose.
        token: TokenKind
        /// A hyperlink target, or empty.
        link: string
    }

module TranscriptCell =
    /// A displayed cell outside the source text: it has no copy text or source range.
    let decoration (cell: TranscriptCell) =
        { cell with
            copyText = ""
            sourceStart = -1
            sourceEnd = -1
        }

[<RequireQualifiedAccess>]
type AlertKind =
    | Note
    | Tip
    | Important
    | Warning
    | Caution

type TranscriptStyle =
    | Prose
    | Heading
    | Subheading
    | Quote
    | Rule
    | AlertHeader of AlertKind
    | AlertBody of AlertKind
    | CodeHeader
    | Code
    | Math
    | TableHeader
    | TableDivider
    | Table
    | DetailHeader
    | Omission
    | ReadFailure
    | UserDivider

type internal TableSubRow =
    {
        physicalEnd: int
        breaks: (int * int) list
    }

type internal TranscriptLine =
    {
        quoteDepth: int
        cells: TranscriptCell array
        breakAfter: bool
        horizontal: bool
        style: TranscriptStyle
        lineStart: int
        lineEnd: int
        tableSubRow: TableSubRow option
    }

type internal PreparedTranscriptLines =
    {
        prefixEnd: int
        finalized: TranscriptLine array list
        tail: TranscriptLine array
    }

type internal TranscriptPrepared = Lazy<PreparedTranscriptLines>

type TranscriptRow
    internal
    (
        entryId: string,
        kind: TranscriptKind,
        cells: TranscriptCell array,
        hardBreakAfter: bool,
        horizontal: bool,
        style: TranscriptStyle,
        sourceStart: int,
        sourceEnd: int,
        ?tableSubRow: TableSubRow
    ) =
    let columns = Array.zeroCreate (cells.Length + 1)

    do
        for index = 0 to cells.Length - 1 do
            columns[index + 1] <- columns[index] + cells[index].width

    let lowerBound before =
        let mutable lo = 0
        let mutable hi = cells.Length

        while lo < hi do
            let mid = lo + (hi - lo) / 2

            if before mid then lo <- mid + 1 else hi <- mid

        lo

    member _.entryId = entryId
    member _.kind = kind
    member _.cells = cells
    member _.hardBreakAfter = hardBreakAfter
    member _.horizontal = horizontal
    member _.style = style
    member _.sourceStart = sourceStart
    member _.sourceEnd = sourceEnd
    member internal _.TableSubRow = tableSubRow
    member _.DisplayWidth = columns[cells.Length]
    member _.IsEmpty = cells.Length = 0

    member internal _.Spacer() =
        TranscriptRow(entryId, kind, [||], hardBreakAfter, horizontal, Prose, -1, -1)

    member internal this.WithPrefix(prefix: TranscriptCell array) =
        if Array.isEmpty prefix then
            this
        else
            TranscriptRow(
                entryId,
                kind,
                Array.append prefix cells,
                hardBreakAfter,
                horizontal,
                style,
                sourceStart,
                sourceEnd,
                ?tableSubRow = tableSubRow
            )

    member internal _.FirstSourceCell =
        cells |> Array.tryFind (fun cell -> cell.sourceStart >= 0)

    member this.FirstToken = this.FirstSourceCell |> Option.map _.token
    member this.FirstSource = this.FirstSourceCell |> Option.map _.sourceStart

    member internal _.FirstVisibleCell(left) =
        lowerBound (fun index -> columns[index] < left)

    member internal _.CellColumn(index) = columns[index]

    member _.VisibleCells(left, width) =
        seq {
            let right = left + width
            let mutable index = lowerBound (fun index -> columns[index] < left)

            while index < cells.Length && columns[index + 1] <= right do
                yield columns[index] - left, cells[index]
                index <- index + 1
        }

    member _.SourceAtColumn(column) =
        let index = lowerBound (fun index -> columns[index + 1] <= column)

        if index = cells.Length then
            sourceEnd
        elif cells[index].sourceStart >= 0 then
            cells[index].sourceStart
        else
            let mutable previous = index - 1

            while previous >= 0 && cells[previous].sourceEnd < 0 do
                previous <- previous - 1

            if previous < 0 then
                sourceStart
            else
                cells[previous].sourceEnd

    member _.ColumnAtSource(position) =
        let index =
            if style = Code then
                lowerBound (fun index -> cells[index].sourceEnd <= position)
            else
                cells
                |> Array.tryFindIndex (fun cell -> cell.sourceEnd > position)
                |> Option.defaultValue cells.Length

        columns[index], (if index = cells.Length then 1 else cells[index].width)

    member _.AdjacentSource(offset, direction) =
        let mutable nearest = sourceEnd

        let consider boundary =
            if
                boundary >= 0
                && (if direction > 0 then
                        boundary > offset && (nearest <= offset || boundary < nearest)
                    else
                        boundary < offset && (nearest >= offset || boundary > nearest))
            then
                nearest <- boundary

        if style = Code then
            let index =
                lowerBound (fun index ->
                    cells[index].sourceStart < offset
                    || (direction > 0 && cells[index].sourceStart = offset))

            let adjacent = if direction > 0 then index else index - 1

            if adjacent >= 0 && adjacent < cells.Length then
                consider cells[adjacent].sourceStart
        else
            for cell in cells do
                consider cell.sourceStart

        if nearest >= 0 && (if direction > 0 then nearest > offset else nearest < offset) then
            Some nearest
        else
            None

    member _.CopyText(start, finish) =
        let result = System.Text.StringBuilder()

        for cell in cells do
            if cell.sourceStart < finish && cell.sourceEnd > start then
                result.Append(cell.copyText) |> ignore

        result.ToString()

    member _.text =
        let result = System.Text.StringBuilder()

        for cell in cells do
            result.Append(cell.text) |> ignore

        result.ToString()
