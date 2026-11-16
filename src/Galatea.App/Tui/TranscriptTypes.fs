namespace Galatea.Tui

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Globalization
open System.Threading
open Galatea.Core
open Galatea.Protocol
open Galatea.Terminal

[<RequireQualifiedAccess>]
type SpineRole =
    | None
    | Single
    | Start
    | Middle
    | End

type TranscriptKind =
    | Message
    | AssistantMessage
    | UserMessage
    | Shell
    | Tool
    | Reasoning
    | Notice
    | Compacted
    | Source

type SummaryRole =
    | StatusPart
    | ActionPart
    | SubjectPart
    | OutcomePart
    | GenericPart

/// Semantic parts precede formatting; punctuation inside a part remains literal.
type TranscriptSummary =
    { parts: (SummaryRole * string) list }

    member this.text =
        this.parts |> List.map snd |> List.filter ((<>) "") |> String.concat " · "

    member this.mapText transform =
        { parts = this.parts |> List.map (fun (role, text) -> role, transform text) }

    static member plain text =
        { parts = if text = "" then [] else [ GenericPart, text ] }

/// The caller owns ordering and stable IDs. Reuse an ID when confirming a stream.
type TranscriptEntry =
    { id: string
      kind: TranscriptKind
      summary: TranscriptSummary
      text: string
      state: ItemState
      complete: bool
      expanded: bool }

    member this.label = this.summary.text

type TranscriptStatePolicy =
    { badge: string option
      active: bool
      needsAttention: bool }

module TranscriptPresentation =
    let statePolicy (state: ItemState) =
        match state with
        | ItemState.None
        | ItemState.Complete
        | ItemState.Shared
        | ItemState.LocalOnly
        | ItemState.NotShared
        | ItemState.Returned
        | ItemState.Settled
        | ItemState.Admitted ->
            { badge = None
              active = false
              needsAttention = false }
        | ItemState.Pending
        | ItemState.Included
        | ItemState.Withdrawn ->
            { badge = Some state.key
              active = false
              needsAttention = false }
        | ItemState.Running ->
            { badge = Some state.key
              active = true
              needsAttention = false }
        // Growing output and local delivery labels need no extra status badge.
        | ItemState.Streaming
        | ItemState.Sending
        | ItemState.Sharing ->
            { badge = None
              active = true
              needsAttention = false }
        | ItemState.Unconfirmed ->
            { badge = None
              active = false
              needsAttention = true }
        | ItemState.Interrupted
        | ItemState.Failed
        | ItemState.Blocked
        | ItemState.Waiting
        | ItemState.Unknown
        | ItemState.Refused
        | ItemState.Indeterminate
        | ItemState.NeedsAttention ->
            { badge =
                Some(
                    if state = ItemState.NeedsAttention then
                        "needs attention"
                    else
                        state.key
                )
              active = false
              needsAttention = true }
        | _ ->
            // An unrecognized state is still visible and warrants inspection.
            { badge = Some state.key
              active = false
              needsAttention = true }

    let label (label: string) (state: ItemState) =
        { parts =
            [ if label <> "" then
                  yield GenericPart, label
              match (statePolicy state).badge with
              | Some badge -> yield StatusPart, badge
              | None -> () ] }

    let summaryBadge state =
        let policy = statePolicy state

        match policy.badge with
        | Some badge -> Some badge
        | None when policy.needsAttention && not (state = ItemState.None) ->
            Some(
                if state = ItemState.NeedsAttention then
                    "needs attention"
                else
                    state.key
            )
        | None -> None

    let private excerpt limit (value: string) =
        let singleLine =
            value
            |> Seq.map (fun c -> if Char.IsWhiteSpace c || Char.IsControl c then ' ' else c)
            |> Seq.toArray
            |> String
            |> fun text -> text.Split(' ', StringSplitOptions.RemoveEmptyEntries) |> String.concat " "

        if singleLine.Length <= limit then
            singleLine
        else
            let mutable cut = 0

            while cut < singleLine.Length
                  && cut + StringInfo.GetNextTextElementLength(singleLine, cut) <= limit - 1 do
                cut <- cut + StringInfo.GetNextTextElementLength(singleLine, cut)

            singleLine.Substring(0, cut).TrimEnd() + "…"

    let approvalLabel (approval: ApprovalSnapshot) =
        match ApprovalStatus.ofKey approval.status |> Result.toOption with
        | Some ApprovalStatus.Reviewing -> "Reviewing"
        | Some ApprovalStatus.AwaitingUser -> "Awaiting approval"
        | Some ApprovalStatus.Approved -> "Approved"
        | Some ApprovalStatus.Denied -> "Approval denied"
        | Some ApprovalStatus.Failed -> "Review failed"
        | Some ApprovalStatus.Cancelled -> "Review cancelled"
        | None -> approval.status

    let withApproval (approval: ApprovalSnapshot option) (summary: TranscriptSummary) =
        match approval with
        | None -> summary
        | Some approval ->
            let parts =
                if ApprovalStatus.ofKey approval.status |> Result.exists ApprovalStatus.isOpen then
                    summary.parts |> List.filter (fun (role, _) -> role <> StatusPart)
                else
                    summary.parts

            { parts = (StatusPart, approvalLabel approval) :: parts }

    /// The header of a tool Call: the host's summary, or the tool name when the host sent none.
    let toolSummary (tool: string) (summary: ToolSummary option) state =
        let action = summary |> Option.map _.action |> Option.defaultValue tool

        let present (value: string option) limit =
            value
            |> Option.map (excerpt limit)
            |> Option.filter (String.IsNullOrWhiteSpace >> not)

        let subject = summary |> Option.bind (fun value -> present value.subject 72)
        let outcome = summary |> Option.bind (fun value -> present value.outcome 100)

        { parts =
            [ match summaryBadge state with
              | Some badge -> yield StatusPart, badge
              | None -> ()
              yield ActionPart, action
              match subject with
              | Some text -> yield SubjectPart, text
              | None -> ()
              match outcome with
              | Some text -> yield OutcomePart, text
              | None -> () ] }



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

/// Proof supplied by the client projection for one entry transition.
/// Append carries only the newly shared-tail text; Unknown requires exact lookup.
[<RequireQualifiedAccess>]
type internal TranscriptSourceChange =
    | Unchanged
    | Append of previousLength: int * text: string
    | Unknown

type TranscriptCell =
    {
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

/// Compact width-independent glyph data. Rows refer to slices of this array;
/// display cells are only materialized by readers of those rows.
[<Struct>]
type internal TranscriptGlyph =
    { text: string
      copyText: string
      width: int
      sourceStart: int
      sourceEnd: int
      emphasis: InlineStyle
      token: TokenKind
      link: string }

type TranscriptStyle =
    | Prose
    | Heading
    | Subheading
    | Quote
    | CodeHeader
    | Code
    | TableHeader
    | TableDivider
    | Table
    | DetailHeader
    | Omission
    | InputPadding

/// Geometry survives cache eviction; styled glyphs are reconstructible from source.
[<Struct>]
type internal TranscriptMetric =
    { sourceStart: int
      sourceEnd: int
      width: int
      columnAndSpace: int }

    member this.Column = this.columnAndSpace >>> 1
    member this.IsSpace = this.columnAndSpace &&& 1 = 1

type internal TranscriptLine = TranscriptGlyph array * bool * bool * TranscriptStyle * int * int

/// Styled glyph arrays shared across conversation snapshots, which several render readers use at once.
/// The cache owns payloads, never snapshots. When it passes its budget it starts again empty:
/// every entry is reconstructible from source, so dropping all of them only costs recomputation.
type private TranscriptGlyphCache() =
    let budget = 8L * 1024L * 1024L
    let items = ConcurrentDictionary<obj, TranscriptGlyph array>(HashIdentity.Reference)
    let mutable bytes = 0L

    member _.TryFind(key) =
        match items.TryGetValue key with
        | true, data -> Some data
        | _ -> None

    member _.Retain(key, data, size) =
        if
            size <= budget
            && items.TryAdd(key, data)
            && Interlocked.Add(&bytes, size) > budget
        then
            items.Clear()
            Interlocked.Exchange(&bytes, 0L) |> ignore

type internal TranscriptAppendState =
    { stablePrefix: int
      firstReferenceBlock: int option
      referenceDefinitionStart: int option
      referenceLabels: string list
      plainTail: bool
      trailingElementStart: int
      fenceTail: bool }

/// A glyph view can read a large line directly from its compact recipe.
/// Small lines may use the shared cache, without making that cache authoritative.
type internal TranscriptGlyphView(count: int, read: int -> TranscriptGlyph) =
    member _.Count = count

    member _.Item
        with get (index: int) = read index

    member _.Values =
        seq {
            for index = 0 to count - 1 do
                yield read index
        }

type internal TranscriptPrepared(source: string, factory: unit -> TranscriptLine list) =
    // One process-wide resource owner preserves the shared bound across immutable snapshots.
    static let glyphCache = TranscriptGlyphCache()

    let prepared =
        lazy
            (factory ()
             |> List.map (fun (glyphs, hardBreak, horizontal, style, start, finish) ->
                 let mutable column = 0
                 let styles = ResizeArray<struct (int * InlineStyle * TokenKind * string)>()
                 let overrides = Dictionary<int, struct (string * string)>()

                 let metrics =
                     glyphs
                     |> Array.mapi (fun index glyph ->
                         column <- column + glyph.width

                         let changed =
                             if styles.Count = 0 then
                                 true
                             else
                                 let struct (_, emphasis, token, link) = styles[styles.Count - 1]
                                 emphasis <> glyph.emphasis || token <> glyph.token || link <> glyph.link

                         if changed then
                             styles.Add(struct (index, glyph.emphasis, glyph.token, glyph.link))

                         let fromSource =
                             glyph.sourceStart >= 0
                             && glyph.sourceEnd >= glyph.sourceStart
                             && glyph.sourceEnd <= source.Length
                             && source
                                 .AsSpan(glyph.sourceStart, glyph.sourceEnd - glyph.sourceStart)
                                 .SequenceEqual(glyph.text.AsSpan())

                         if not fromSource || glyph.copyText <> glyph.text then
                             overrides.Add(index, struct (glyph.text, glyph.copyText))

                         { sourceStart = glyph.sourceStart
                           sourceEnd = glyph.sourceEnd
                           width = glyph.width
                           columnAndSpace = (column <<< 1) ||| (if glyph.text = " " then 1 else 0) })

                 let runs = styles.ToArray()

                 let read index =
                     let metric = metrics[index]

                     let text, copyText =
                         match overrides.TryGetValue index with
                         | true, struct (text, copyText) -> text, copyText
                         | _ ->
                             let text =
                                 source.Substring(metric.sourceStart, metric.sourceEnd - metric.sourceStart)

                             text, text

                     let mutable lo = 0
                     let mutable hi = runs.Length - 1

                     while lo < hi do
                         let mid = lo + (hi - lo + 1) / 2
                         let struct (first, _, _, _) = runs[mid]
                         if first <= index then lo <- mid else hi <- mid - 1

                     let struct (_, emphasis, token, link) = runs[lo]

                     { text = text
                       copyText = copyText
                       width = metric.width
                       sourceStart = metric.sourceStart
                       sourceEnd = metric.sourceEnd
                       emphasis = emphasis
                       token = token
                       link = link }

                 (metrics, hardBreak, horizontal, style, start, finish), obj (), read)
             |> List.toArray)

    let geometry = lazy (prepared.Value |> Array.map (fun (geometry, _, _) -> geometry))
    member _.Geometry = geometry.Value

    member _.Glyphs(line) =
        let (metrics, _, _, _, _, _), key, read = prepared.Value[line]

        match glyphCache.TryFind key with
        | Some glyphs -> TranscriptGlyphView(glyphs.Length, fun index -> glyphs[index])
        | None when metrics.Length <= 4096 ->
            let glyphs = Array.init metrics.Length read

            let size =
                256L
                + (glyphs
                   |> Array.sumBy (fun glyph ->
                       128L
                       + int64 (glyph.text.Length + glyph.copyText.Length + glyph.link.Length) * 2L))

            glyphCache.Retain(key, glyphs, size)
            TranscriptGlyphView(glyphs.Length, fun index -> glyphs[index])
        | None -> TranscriptGlyphView(metrics.Length, read)

/// Slices retain geometry and a recipe, not an unbounded styled glyph array.
/// Appended code rows use a persistent balanced tree, so a new delta adds only
/// its own metrics and glyphs while earlier reading snapshots stay valid.
type internal TranscriptSlice
    private
    (
        metrics: TranscriptMetric array,
        first: int,
        count: int,
        glyphs: unit -> TranscriptGlyphView,
        children: struct (TranscriptSlice * TranscriptSlice) option
    ) =
    let totalCount, height, totalColumns =
        match children with
        | Some(struct (left, right)) ->
            left.Count + right.Count, 1 + max left.Height right.Height, left.TotalColumns + right.TotalColumns
        | None ->
            let origin = if first = 0 then 0 else metrics[first - 1].Column

            let columns =
                if count = 0 then
                    0
                else
                    metrics[first + count - 1].Column - origin

            count, 1, columns

    new(metrics, first, count, glyphs) = TranscriptSlice(metrics, first, count, glyphs, None)

    member _.Count = totalCount
    member private _.Height = height
    member private _.Children = children
    member private _.TotalColumns = totalColumns

    member private this.GlyphLeaf(index) =
        match children with
        | None -> this, index
        | Some(struct (left, right)) ->
            if index < left.Count then
                left.GlyphLeaf index
            else
                right.GlyphLeaf(index - left.Count)

    member private _.DirectGlyphs =
        let values = glyphs ()
        TranscriptGlyphView(count, fun index -> values[first + index])

    member this.Glyphs =
        let mutable previousGlyphs = Unchecked.defaultof<TranscriptGlyphView>
        let mutable previousStart = -1
        let mutable previousEnd = -1

        TranscriptGlyphView(
            totalCount,
            fun index ->
                if index < previousStart || index >= previousEnd then
                    let leaf, localIndex = this.GlyphLeaf index
                    previousGlyphs <- leaf.DirectGlyphs
                    previousStart <- index - localIndex
                    previousEnd <- previousStart + leaf.Count

                previousGlyphs[index - previousStart]
        )

    member this.Metric(index) =
        match children with
        | None -> metrics[first + index]
        | Some(struct (left, right)) ->
            if index < left.Count then
                left.Metric index
            else
                right.Metric(index - left.Count)

    member this.Column(index) =
        match children with
        | None ->
            let origin = if first = 0 then 0 else metrics[first - 1].Column

            (if index = 0 then origin
             elif index = count then origin + totalColumns
             else metrics[first + index - 1].Column)
            - origin
        | Some(struct (left, right)) ->
            if index < left.Count then left.Column index
            elif index = totalCount then totalColumns
            else left.TotalColumns + right.Column(index - left.Count)

    static member Append(left: TranscriptSlice, right: TranscriptSlice) =
        if left.Count = 0 then
            right
        elif right.Count = 0 then
            left
        else
            let branch (left: TranscriptSlice) (right: TranscriptSlice) =
                TranscriptSlice(
                    [||],
                    0,
                    0,
                    (fun () -> failwith "A joined slice has no direct glyph recipe"),
                    Some(struct (left, right))
                )

            let rebalance (left: TranscriptSlice) (right: TranscriptSlice) =
                if left.Height > right.Height + 1 then
                    match left.Children with
                    | Some(struct (leftLeft, leftRight)) when leftLeft.Height >= leftRight.Height ->
                        branch leftLeft (branch leftRight right)
                    | Some(struct (leftLeft, leftRight)) ->
                        match leftRight.Children with
                        | Some(struct (middleLeft, middleRight)) ->
                            branch (branch leftLeft middleLeft) (branch middleRight right)
                        | None -> branch leftLeft (branch leftRight right)
                    | None -> branch left right
                elif right.Height > left.Height + 1 then
                    match right.Children with
                    | Some(struct (rightLeft, rightRight)) when rightRight.Height >= rightLeft.Height ->
                        branch (branch left rightLeft) rightRight
                    | Some(struct (rightLeft, rightRight)) ->
                        match rightLeft.Children with
                        | Some(struct (middleLeft, middleRight)) ->
                            branch (branch left middleLeft) (branch middleRight rightRight)
                        | None -> branch (branch left rightLeft) rightRight
                    | None -> branch left right
                else
                    branch left right

            let rec join (left: TranscriptSlice) (right: TranscriptSlice) =
                if left.Height > right.Height + 1 then
                    match left.Children with
                    | Some(struct (leftLeft, leftRight)) -> rebalance leftLeft (join leftRight right)
                    | None -> branch left right
                elif right.Height > left.Height + 1 then
                    match right.Children with
                    | Some(struct (rightLeft, rightRight)) -> rebalance (join left rightLeft) rightRight
                    | None -> branch left right
                else
                    branch left right

            join left right

    /// Plain ASCII appends retain source and metrics, never a styled glyph array.
    static member PlainAscii(text: string, sourceStart: int) =
        let metrics =
            Array.init text.Length (fun index ->
                { sourceStart = sourceStart + index
                  sourceEnd = sourceStart + index + 1
                  width = 1
                  columnAndSpace = ((index + 1) <<< 1) ||| (if text[index] = ' ' then 1 else 0) })

        TranscriptSlice(
            metrics,
            0,
            metrics.Length,
            fun () ->
                TranscriptGlyphView(
                    text.Length,
                    fun index ->
                        let value = TextWidth.display text index 1

                        { text = value
                          copyText = value
                          width = 1
                          sourceStart = sourceStart + index
                          sourceEnd = sourceStart + index + 1
                          emphasis = InlineStyle.None
                          token = Plain
                          link = "" }
                )
        )

    static member Direct(glyphs: TranscriptGlyph array) =
        let mutable column = 0

        let metrics =
            glyphs
            |> Array.map (fun glyph ->
                column <- column + glyph.width

                { sourceStart = glyph.sourceStart
                  sourceEnd = glyph.sourceEnd
                  width = glyph.width
                  columnAndSpace = (column <<< 1) ||| (if glyph.text = " " then 1 else 0) })

        TranscriptSlice(
            metrics,
            0,
            glyphs.Length,
            fun () -> TranscriptGlyphView(glyphs.Length, fun index -> glyphs[index])
        )

/// A row owns immutable geometry and a slice of compact glyph data. Public
/// access never exposes the backing array, and does not retain display cells.
type TranscriptRow
    internal
    (
        entryId: string,
        kind: TranscriptKind,
        glyphs: TranscriptSlice,
        sourceShift: int,
        hardBreakAfter: bool,
        horizontal: bool,
        style: TranscriptStyle,
        sourceStart: int,
        sourceEnd: int
    ) =
    member _.entryId = entryId
    member _.kind = kind
    member _.hardBreakAfter = hardBreakAfter
    member _.horizontal = horizontal
    member _.style = style
    member _.sourceStart = sourceStart
    member _.sourceEnd = sourceEnd

    member internal _.Shift(offset) =
        TranscriptRow(
            entryId,
            kind,
            glyphs,
            sourceShift + offset,
            hardBreakAfter,
            horizontal,
            style,
            sourceStart + offset,
            sourceEnd + offset
        )

    member internal _.AppendCode(text: string, endOffset: int) =
        let added = TranscriptSlice.PlainAscii(text, endOffset - text.Length - sourceShift)

        TranscriptRow(
            entryId,
            kind,
            TranscriptSlice.Append(glyphs, added),
            sourceShift,
            false,
            true,
            Code,
            sourceStart,
            endOffset
        )

    member internal _.Spacer() =
        TranscriptRow(entryId, kind, TranscriptSlice.Direct [||], 0, hardBreakAfter, horizontal, Prose, -1, -1)

    member internal _.WithPrefix(prefix: TranscriptSlice) =
        TranscriptRow(
            entryId,
            kind,
            TranscriptSlice.Append(prefix, glyphs),
            sourceShift,
            hardBreakAfter,
            horizontal,
            style,
            sourceStart,
            sourceEnd
        )

    member private _.Cell(glyph: TranscriptGlyph) : TranscriptCell =
        { text = glyph.text
          copyText = glyph.copyText
          width = glyph.width
          sourceStart =
            if glyph.sourceStart < 0 then
                glyph.sourceStart
            else
                glyph.sourceStart + sourceShift
          sourceEnd =
            if glyph.sourceEnd < 0 then
                glyph.sourceEnd
            else
                glyph.sourceEnd + sourceShift
          emphasis = glyph.emphasis
          token = glyph.token
          link = glyph.link }

    member _.FirstToken =
        let mutable first = 0

        while first < glyphs.Count && glyphs.Metric(first).sourceStart < 0 do
            first <- first + 1

        if first = glyphs.Count then
            None
        else
            Some glyphs.Glyphs[first].token

    member _.IsEmpty = glyphs.Count = 0

    member _.FirstSource =
        seq {
            for index = 0 to glyphs.Count - 1 do
                yield glyphs.Metric index
        }
        |> Seq.tryFind (fun glyph -> glyph.sourceStart >= 0)
        |> Option.map (fun glyph -> glyph.sourceStart + sourceShift)

    member this.VisibleCells(left, width) =
        seq {
            let values = glyphs.Glyphs
            let mutable lo = 0
            let mutable hi = glyphs.Count

            while lo < hi do
                let mid = lo + (hi - lo) / 2

                if glyphs.Column mid < left then
                    lo <- mid + 1
                else
                    hi <- mid

            let mutable index = lo

            while index < glyphs.Count && glyphs.Column index < left + width do
                if glyphs.Column(index + 1) <= left + width then
                    yield glyphs.Column index - left, this.Cell values[index]

                index <- index + 1
        }

    member _.SourceBoundaries =
        seq {
            for index = 0 to glyphs.Count - 1 do
                let glyph = glyphs.Metric index

                if glyph.sourceStart >= 0 then
                    yield glyph.sourceStart + sourceShift

            if sourceEnd >= 0 then
                yield sourceEnd
        }

    member _.SourceAtColumn(column) =
        let mutable lo = 0
        let mutable hi = glyphs.Count

        while lo < hi do
            let mid = lo + (hi - lo) / 2

            if glyphs.Column(mid + 1) <= column then
                lo <- mid + 1
            else
                hi <- mid

        if lo = glyphs.Count then
            sourceEnd
        elif glyphs.Metric(lo).sourceStart >= 0 then
            glyphs.Metric(lo).sourceStart + sourceShift
        else
            let mutable previous = lo - 1

            while previous >= 0 && glyphs.Metric(previous).sourceEnd < 0 do
                previous <- previous - 1

            if previous < 0 then
                sourceStart
            else
                glyphs.Metric(previous).sourceEnd + sourceShift

    member _.ColumnAtSource(position) =
        let mutable index = 0

        if kind = Source || style = Code then
            let mutable hi = glyphs.Count

            while index < hi do
                let mid = index + (hi - index) / 2
                let metric = glyphs.Metric(mid)

                if metric.sourceEnd < 0 || metric.sourceEnd + sourceShift <= position then
                    index <- mid + 1
                else
                    hi <- mid
        else
            while index < glyphs.Count
                  && (let metric = glyphs.Metric(index) in

                      (if metric.sourceEnd < 0 then
                           -1
                       else
                           metric.sourceEnd + sourceShift)
                      <= position) do
                index <- index + 1

        glyphs.Column index,
        (if index = glyphs.Count then
             1
         else
             glyphs.Column(index + 1) - glyphs.Column index)

    member this.AdjacentSource(offset, direction) =
        if kind = Source || style = Code then
            let mutable lo = 0
            let mutable hi = glyphs.Count

            while lo < hi do
                let mid = lo + (hi - lo) / 2
                let metric = glyphs.Metric(mid)

                let start =
                    if metric.sourceStart < 0 then
                        -1
                    else
                        metric.sourceStart + sourceShift

                if metric.sourceStart < 0 || start < offset || (direction > 0 && start = offset) then
                    lo <- mid + 1
                else
                    hi <- mid

            if direction > 0 then
                if lo < glyphs.Count then
                    let metric = glyphs.Metric(lo)

                    if metric.sourceStart < 0 then
                        None
                    else
                        Some(metric.sourceStart + sourceShift)
                elif sourceEnd > offset then
                    Some sourceEnd
                else
                    None
            elif sourceEnd < offset then
                Some sourceEnd
            elif lo > 0 && glyphs.Metric(lo - 1).sourceStart >= 0 then
                Some(glyphs.Metric(lo - 1).sourceStart + sourceShift)
            else
                None
        else
            this.SourceBoundaries
            |> Seq.filter (fun boundary ->
                if direction > 0 then
                    boundary > offset
                else
                    boundary < offset)
            |> Seq.fold
                (fun candidate boundary ->
                    Some(
                        match candidate with
                        | None -> boundary
                        | Some old -> if direction > 0 then min old boundary else max old boundary
                    ))
                None

    member this.cells: TranscriptCell list =
        [ for glyph in glyphs.Glyphs.Values do
              yield this.Cell glyph ]

    member _.CopyText(start, finish) =
        let result = System.Text.StringBuilder()
        let values = glyphs.Glyphs
        let mutable first = 0

        if kind = Source then
            let mutable hi = glyphs.Count

            while first < hi do
                let mid = first + (hi - first) / 2
                let metric = glyphs.Metric(mid)

                if metric.sourceEnd < 0 || metric.sourceEnd + sourceShift <= start then
                    first <- mid + 1
                else
                    hi <- mid

        let mutable index = first

        while index < values.Count
              && (kind <> Source
                  || values[index].sourceStart < 0
                  || values[index].sourceStart + sourceShift < finish) do
            let glyph = values[index]

            let cellStart =
                if glyph.sourceStart < 0 then
                    glyph.sourceStart
                else
                    glyph.sourceStart + sourceShift

            let cellEnd =
                if glyph.sourceEnd < 0 then
                    glyph.sourceEnd
                else
                    glyph.sourceEnd + sourceShift

            if cellStart < finish && cellEnd > start then
                result.Append(glyph.copyText) |> ignore

            index <- index + 1

        result.ToString()

    member _.text =
        let text = System.Text.StringBuilder()

        for glyph in glyphs.Glyphs.Values do
            text.Append(glyph.text) |> ignore

        text.ToString()

    member _.DisplayWidth = glyphs.Column glyphs.Count
