namespace Galatea.Tui

open System
open System.Collections.Generic
open System.Globalization
open System.Text.Json
open Galatea.Core
open Galatea.Protocol
open Galatea.Terminal
open Markdig
open Markdig.Syntax
open Markdig.Syntax.Inlines

type TranscriptKind =
    | Message
    | AssistantMessage
    | UserMessage
    | Shell
    | Tool
    | Reasoning
    | Notice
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
      target: string option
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

    let private field (name: string) (value: JsonElement) =
        let mutable found = Unchecked.defaultof<JsonElement>

        if value.ValueKind = JsonValueKind.Object && value.TryGetProperty(name, &found) then
            Some found
        else
            None

    let private stringField name value =
        field name value
        |> Option.bind (fun item ->
            if item.ValueKind = JsonValueKind.String then
                item.GetString() |> Option.ofObj
            else
                None)

    let private numberField name value =
        field name value
        |> Option.bind (fun item ->
            let mutable number = 0L

            if item.ValueKind = JsonValueKind.Number && item.TryGetInt64(&number) then
                Some number
            else
                None)

    let private arrayCount name value =
        field name value
        |> Option.bind (fun item ->
            if item.ValueKind = JsonValueKind.Array then
                Some(item.GetArrayLength())
            else
                None)

    let private objectPreview (value: string option) (describe: JsonElement -> string option) =
        value
        |> Option.bind (fun text ->
            try
                use document = JsonDocument.Parse text
                describe document.RootElement
            with :? JsonException ->
                None)

    let approvalLabel (approval: ApprovalSnapshot) =
        match ApprovalStatus.tryOfKey approval.status with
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
                if ApprovalStatus.tryOfKey approval.status |> Option.exists ApprovalStatus.isOpen then
                    summary.parts |> List.filter (fun (role, _) -> role <> StatusPart)
                else
                    summary.parts

            { parts = (StatusPart, approvalLabel approval) :: parts }

    /// Use only the call's recorded arguments and result preview for its header.
    /// The full result remains in the entry's source text for expansion and copy.
    let toolLabel target arguments result problem state =
        let operation =
            if target = "shell" then
                objectPreview arguments (stringField "operation")
            else
                None

        let action =
            match target with
            | "open" -> "Read"
            | "search" -> "Search"
            | "apply_patch" -> "Edit"
            | "shell" when
                operation = Some "run"
                && objectPreview arguments (stringField "target") = Some "host"
                ->
                "Run on host"
            | "shell" when operation = Some "interact" -> "Interact"
            | "shell" when operation = Some "terminate" -> "Terminate"
            | "shell" -> "Run"
            | "check" -> "Check"
            | "delegate" -> "Delegate"
            | _ -> target

        let subject =
            objectPreview arguments (fun args ->
                match target with
                | "search" ->
                    stringField "query" args
                    |> Option.map (fun query ->
                        let path = stringField "path" args |> Option.defaultValue ""
                        if path = "" then query else query + " in " + path)
                | "open" ->
                    stringField "path" args
                    |> Option.orElseWith (fun () -> stringField "digest" args)
                | "apply_patch" ->
                    field "changes" args
                    |> Option.bind (fun changes ->
                        if changes.ValueKind <> JsonValueKind.Array then
                            None
                        elif changes.GetArrayLength() = 1 then
                            changes.EnumerateArray() |> Seq.tryHead |> Option.bind (stringField "path")
                        else
                            Some(sprintf "%d files" (changes.GetArrayLength())))
                | "shell" ->
                    stringField "command" args
                    |> Option.orElseWith (fun () -> stringField "code" args)
                | _ -> stringField "path" args |> Option.orElseWith (fun () -> stringField "name" args))
            |> Option.map (excerpt 72)

        let outcome =
            problem
            |> Option.filter (String.IsNullOrWhiteSpace >> not)
            |> Option.map (excerpt 100)
            |> Option.orElseWith (fun () ->
                objectPreview result (fun value ->
                    match target with
                    | "open" ->
                        // A successful read needs no technical outcome beside its path.
                        // Keep an empty projection so the raw JSON excerpt is not used.
                        stringField "problem" value
                        |> Option.map (excerpt 100)
                        |> Option.defaultValue ""
                        |> Some
                    | "search" ->
                        arrayCount "hits" value
                        |> Option.map (fun count ->
                            let noun = if count = 1 then "match" else "matches"

                            let more =
                                match field "complete" value with
                                | Some flag when flag.ValueKind = JsonValueKind.False -> ", more available"
                                | _ -> ""

                            sprintf "%d %s%s" count noun more)
                    | "apply_patch" ->
                        match arrayCount "confirmed" value, arrayCount "unresolved" value with
                        | Some changed, Some unresolved ->
                            let changed = sprintf "%d changed" changed

                            if unresolved > 0 then
                                Some(sprintf "%s, %d unresolved" changed unresolved)
                            else
                                Some changed
                        | _ -> None
                    | "shell" ->
                        numberField "exit_code" value
                        |> Option.map (sprintf "exit %d")
                        |> Option.orElseWith (fun () -> stringField "command_state" value)
                    | _ -> None)
                |> Option.orElseWith (fun () ->
                    result
                    |> Option.filter (String.IsNullOrWhiteSpace >> not)
                    |> Option.map (excerpt 100)))
            |> Option.filter (String.IsNullOrWhiteSpace >> not)

        let badge = summaryBadge state

        { parts =
            [ match badge with
              | Some badge -> yield StatusPart, badge
              | None -> ()
              yield ActionPart, action
              match subject with
              | Some text when text <> "" -> yield SubjectPart, text
              | _ -> ()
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

type private SelectedSpan =
    { entryId: string
      region: TranscriptRegion
      start: int
      finish: int
      source: string
      visibleRanges: (int * int) list
      displayCopy: string option
      observedLength: int
      appendedFragments: string list
      trailingElement: string option }

/// Proof supplied by the client projection for one entry transition.
/// Append carries only the newly shared-tail text; Unknown requires exact lookup.
[<RequireQualifiedAccess>]
type internal TranscriptSourceChange =
    | Unchanged
    | Append of previousLength: int * text: string
    | Unknown

type private TranscriptSelection =
    { anchor: TranscriptPosition
      active: TranscriptPosition
      spans: SelectedSpan list }

/// A reading bookmark retains the same selection contract as a live view.
type TranscriptBookmark =
    private
        { topAnchor: TranscriptPosition option
          cursor: TranscriptPosition option
          selection: TranscriptSelection option
          follow: bool
          horizontal: int
          keyboardSelecting: bool }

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
    | Quote
    | Code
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

module private TranscriptGlyphCache =
    // Shared across conversation snapshots. The cache owns payloads, never snapshots.
    let budget = 8L * 1024L * 1024L
    let gate = obj ()
    let items = Dictionary<obj, LinkedListNode<obj * TranscriptGlyph array * int64>>()
    let order = LinkedList<obj * TranscriptGlyph array * int64>()
    let mutable bytes = 0L

    let tryFind key =
        lock gate (fun () ->
            match items.TryGetValue key with
            | true, node ->
                order.Remove node
                order.AddLast node
                let _, data, _ = node.Value
                Some data
            | _ -> None)

    let retain key data size =
        lock gate (fun () ->
            match items.TryGetValue key with
            | true, node ->
                order.Remove node
                order.AddLast node
            | _ when size <= budget ->
                while bytes + size > budget && order.Count > 0 do
                    let oldKey, _, oldSize = (order.First |> Option.ofObj |> Option.get).Value
                    items.Remove oldKey |> ignore
                    order.RemoveFirst()
                    bytes <- bytes - oldSize

                let node = order.AddLast((key, data, size))
                items.Add(key, node)
                bytes <- bytes + size
            | _ -> ())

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

        match TranscriptGlyphCache.tryFind key with
        | Some glyphs -> TranscriptGlyphView(glyphs.Length, fun index -> glyphs[index])
        | None when metrics.Length <= 4096 ->
            let glyphs = Array.init metrics.Length read

            let size =
                256L
                + (glyphs
                   |> Array.sumBy (fun glyph ->
                       128L
                       + int64 (glyph.text.Length + glyph.copyText.Length + glyph.link.Length) * 2L))

            TranscriptGlyphCache.retain key glyphs size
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

                if glyphs.Metric(mid).sourceEnd + sourceShift <= position then
                    index <- mid + 1
                else
                    hi <- mid
        else
            while index < glyphs.Count && glyphs.Metric(index).sourceEnd + sourceShift <= position do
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
                let start = glyphs.Metric(mid).sourceStart + sourceShift

                if start < offset || (direction > 0 && start = offset) then
                    lo <- mid + 1
                else
                    hi <- mid

            if direction > 0 then
                if lo < glyphs.Count then
                    Some(glyphs.Metric(lo).sourceStart + sourceShift)
                elif sourceEnd > offset then
                    Some sourceEnd
                else
                    None
            elif sourceEnd < offset then
                Some sourceEnd
            elif lo > 0 then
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

                if glyphs.Metric(mid).sourceEnd + sourceShift <= start then
                    first <- mid + 1
                else
                    hi <- mid

        let mutable index = first

        while index < values.Count
              && (kind <> Source || values[index].sourceStart + sourceShift < finish) do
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

module internal TranscriptMarkdown =
    let pipeline =
        MarkdownPipelineBuilder().UsePipeTables().UseEmphasisExtras().UseAutoLinks().UsePreciseSourceLocation().Build()

    /// The grapheme boundary at or before an offset.
    let snap (text: string) offset =
        let offset = max 0 (min text.Length offset)
        let mutable position = 0
        let mutable boundary = 0

        while position < offset do
            position <- position + StringInfo.GetNextTextElementLength(text, position)

            if position <= offset then
                boundary <- position

        boundary

module internal TranscriptLayout =
    // An unfinished fenced block can keep only its opener in Span. Its
    // retained physical lines are the authoritative extent of a top-level code
    // body. Container code needs its own prefix mapping; keep that parser path.
    let private blockEnd (block: Block) =
        match block with
        | :? FencedCodeBlock as fence when fence.Lines.Count > 0 && (fence.Parent :? MarkdownDocument) ->
            let last = fence.Lines.Lines[fence.Lines.Count - 1]
            max block.Span.End (max last.Position last.Slice.End)
        | _ -> block.Span.End

    let private summarySeparator = " · "

    type private SummaryPart =
        { role: SummaryRole
          text: string
          start: int }

    type private SummarySpec =
        { text: string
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
              let text = string enumerator.Current

              yield
                  { text = text
                    sourceStart = part.start + start
                    sourceEnd = part.start + start + text.Length } ]

    let private specWidth specs =
        specs |> List.sumBy (fun spec -> TextWidth.measure spec.text)

    let private omission simpleSymbols =
        let marker = if simpleSymbols then "..." else "…"

        [ for character in marker do
              yield
                  { text = string character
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
                sourceStart = start + 1
                sourceEnd = start + 2 }
              { text = " "
                sourceStart = start + 2
                sourceEnd = start + 3 } ]
        else
            [ { text = " "
                sourceStart = start
                sourceEnd = start + 1 }
              { text = "·"
                sourceStart = start + 1
                sourceEnd = start + 2 }
              { text = " "
                sourceStart = start + 2
                sourceEnd = start + 3 } ]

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

        joinParts simpleSymbols rendered
        |> clipSpecs simpleSymbols (width - TextWidth.measure marker) false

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
              copyText = if spec.sourceStart < 0 then "" else text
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

    let private ascii = Array.init 128 (char >> string)

    let private elementAt (text: string) offset =
        let length = StringInfo.GetNextTextElementLength(text, offset)

        if length = 1 && int text[offset] < ascii.Length then
            ascii[int text[offset]]
        else
            text.Substring(offset, length)

    let clusters (text: string) baseOffset : TranscriptGlyph array =
        let elements = StringInfo.GetTextElementEnumerator text

        [| while elements.MoveNext() do
               let value = elementAt text elements.ElementIndex
               let width = max 1 (TextWidth.measure value)
               let start = baseOffset + elements.ElementIndex
               let finish = start + value.Length

               if value = "\t" then
                   for index = 1 to 4 do
                       yield
                           { text = " "
                             copyText = if index = 1 then "\t" else ""
                             width = 1
                             sourceStart = start
                             sourceEnd = finish
                             emphasis = InlineStyle.None
                             token = Plain
                             link = "" }
               else
                   yield
                       { text = if value |> Seq.exists Char.IsControl then "�" else value
                         copyText = if value |> Seq.exists Char.IsControl then "�" else value
                         width = width
                         sourceStart = start
                         sourceEnd = finish
                         emphasis = InlineStyle.None
                         token = Plain
                         link = "" } |]

    /// Cells of a code line with the token of each character.
    let codeCells (line: string) baseOffset (tokens: TokenKind array) =
        clusters line baseOffset
        |> Array.map (fun cell ->
            let index = cell.sourceStart - baseOffset

            if index >= 0 && index < tokens.Length then
                { cell with token = tokens[index] }
            else
                cell)

    type private InlineMap =
        { hidden: bool array
          styles: InlineStyle array
          links: string array }

    let private inlineMap (source: string) (parsed: MarkdownDocument) =
        let hidden = Array.create source.Length false
        let styles = Array.create source.Length InlineStyle.None
        let links = Array.create source.Length ""

        let mark start finish =
            for index = max 0 start to min source.Length finish - 1 do
                hidden[index] <- true

        let apply start finish style =
            for index = max 0 start to min source.Length finish - 1 do
                styles[index] <- styles[index] ||| style

        let linkText start finish target =
            for index = max 0 start to min source.Length finish - 1 do
                links[index] <- target

        let escapable value =
            (value >= '!' && value <= '/')
            || (value >= ':' && value <= '@')
            || (value >= '[' && value <= '`')
            || (value >= '{' && value <= '~')

        // Markdig's source spans include syntax delimiters. Its full-document
        // tree resolves reference links and markup spanning physical lines.
        let rec walk (item: Inline) =
            match item with
            | :? EmphasisInline as emphasis ->
                let count = emphasis.DelimiterCount
                mark emphasis.Span.Start (emphasis.Span.Start + count)
                mark (emphasis.Span.End - count + 1) (emphasis.Span.End + 1)

                let style =
                    if emphasis.DelimiterChar = '~' then InlineStyle.Strike
                    elif count >= 2 then InlineStyle.Strong
                    else InlineStyle.Emphasis

                apply (emphasis.Span.Start + count) (emphasis.Span.End - count + 1) style
                walkChildren emphasis
            | :? CodeInline as code ->
                let mutable count = 0

                while code.Span.Start + count <= code.Span.End
                      && source[code.Span.Start + count] = '`' do
                    count <- count + 1

                if count > 0 then
                    mark code.Span.Start (code.Span.Start + count)
                    mark (code.Span.End - count + 1) (code.Span.End + 1)
                    apply (code.Span.Start + count) (code.Span.End - count + 1) InlineStyle.Code
            | :? LinkInline as link when not link.IsImage ->
                let children = [ for child in link -> child ]

                match children with
                | first :: _ ->
                    let last = List.last children
                    mark link.Span.Start first.Span.Start
                    mark (last.Span.End + 1) (link.Span.End + 1)
                    apply first.Span.Start (last.Span.End + 1) InlineStyle.Link
                    linkText first.Span.Start (last.Span.End + 1) (link.Url |> Option.ofObj |> Option.defaultValue "")
                    walkChildren link
                | [] -> ()
            | :? LiteralInline as literal ->
                // Consume an escape pair together so a run of backslashes
                // retains one visible backslash for each pair.
                let mutable index = max 0 literal.Span.Start
                let finish = min source.Length (literal.Span.End + 1)

                while index < finish do
                    if index + 1 < source.Length && source[index] = '\\' && escapable source[index + 1] then
                        mark index (index + 1)
                        index <- index + 2
                    else
                        index <- index + 1
            | :? ContainerInline as container -> walkChildren container
            | _ -> ()

        and walkChildren (container: ContainerInline) =
            for child in container do
                walk child

        let rec walkBlock (block: Block) =
            match block with
            | :? LeafBlock as leaf -> leaf.Inline |> Option.ofObj |> Option.iter walkChildren
            | :? ContainerBlock as container ->
                for child in container do
                    walkBlock child
            | _ -> ()

        for block in parsed do
            walkBlock block

        { hidden = hidden
          styles = styles
          links = links }

    let private lineCells (line: string) baseOffset (markup: InlineMap) =
        let result = ResizeArray<TranscriptGlyph>()
        let mutable index = 0

        while index < line.Length do
            let absolute = baseOffset + index

            if markup.hidden[absolute] then
                index <- index + 1
            else
                let element = elementAt line index

                let displayed =
                    if element = "\t" then " "
                    elif element |> Seq.exists Char.IsControl then "�"
                    else element

                let count = if element = "\t" then 4 else 1

                for countIndex = 1 to count do
                    result.Add
                        { text = displayed
                          copyText =
                            if element = "\t" then
                                (if countIndex = 1 then "\t" else "")
                            else
                                displayed
                          width =
                            if element = "\t" then
                                1
                            else
                                max 1 (TextWidth.measure element)
                          sourceStart = absolute
                          sourceEnd = absolute + element.Length
                          emphasis = markup.styles[absolute]
                          token = Plain
                          link = markup.links[absolute] }

                index <- index + element.Length

        result.ToArray()

    let private splitLines (source: string) =
        let lines = ResizeArray<string * int * bool>()
        let mutable start = 0

        for i = 0 to source.Length - 1 do
            if source[i] = '\n' then
                lines.Add(source.Substring(start, i - start), start, true)
                start <- i + 1

        lines.Add(source.Substring(start), start, false)
        lines |> Seq.toList

    let private tableCells
        simpleSymbols
        (source: string)
        (parts: (string * int) list)
        (widths: int array)
        (markup: InlineMap)
        =
        let parts = parts |> List.toArray

        [| for column = 0 to parts.Length - 1 do
               let value, position = parts[column]
               let cells = lineCells value position markup
               yield! cells

               let width = cells |> Array.sumBy _.width
               let target = if column < widths.Length then widths[column] else width

               for _ = 1 to max 0 (target - width) do
                   yield
                       { text = " "
                         copyText = ""
                         width = 1
                         sourceStart = -1
                         sourceEnd = -1
                         emphasis = InlineStyle.None
                         token = Plain
                         link = "" }

               if column + 1 < parts.Length then
                   let nextPosition = snd parts[column + 1]

                   let separator =
                       source.IndexOf('|', position + value.Length, max 0 (nextPosition - position - value.Length))

                   yield
                       { text = " "
                         copyText = ""
                         width = 1
                         sourceStart = -1
                         sourceEnd = -1
                         emphasis = InlineStyle.None
                         token = Plain
                         link = "" }

                   yield
                       { text = if simpleSymbols then "|" else "│"
                         copyText = "\t"
                         width = 1
                         sourceStart = separator
                         sourceEnd = if separator < 0 then -1 else separator + 1
                         emphasis = InlineStyle.None
                         token = Plain
                         link = "" }

                   yield
                       { text = " "
                         copyText = ""
                         width = 1
                         sourceStart = -1
                         sourceEnd = -1
                         emphasis = InlineStyle.None
                         token = Plain
                         link = "" } |]

    let private classifyLines simpleSymbols (source: string) =
        let parsed = Markdown.Parse(source, TranscriptMarkdown.pipeline)
        let markup = inlineMap source parsed
        let lines = splitLines source |> List.toArray
        let styles = Array.create lines.Length Prose
        let code = Array.create lines.Length false
        let skipped = Array.create lines.Length false
        let tokens: TokenKind array option array = Array.create lines.Length None
        let tables = Dictionary<int, (string * int) list * int array>()
        let offsets = lines |> Array.map (fun (_, offset, _) -> offset)

        let lineAt position =
            let mutable low = 0
            let mutable high = offsets.Length - 1
            let mutable result = 0

            while low <= high do
                let middle = (low + high) / 2

                if offsets[middle] <= position then
                    result <- middle
                    low <- middle + 1
                else
                    high <- middle - 1

            result

        let lineRange (block: Block) =
            lineAt block.Span.Start, lineAt (blockEnd block)

        let hide start finish =
            for position = max 0 start to min source.Length finish - 1 do
                markup.hidden[position] <- true

        let rec classify (block: Block) =
            match block with
            | :? FencedCodeBlock as fence ->
                let first, last = lineRange fence

                for index = first to last do
                    styles[index] <- Code
                    code[index] <- true

                // Markdig distinguishes an actual closer from a different
                // marker in the body. Keep an unfinished opener readable.
                if fence.ClosingFencedCharCount > 0 then
                    skipped[first] <- true
                    skipped[last] <- true

                let language = fence.Info |> Option.ofObj |> Option.bind CodeHighlight.language
                let mutable highlight = CodeHighlight.Normal

                for index = first + 1 to (if fence.ClosingFencedCharCount > 0 then last - 1 else last) do
                    match language with
                    | Some lexer ->
                        let line, _, _ = lines[index]
                        let kinds, next = CodeHighlight.line lexer highlight line
                        tokens[index] <- Some kinds
                        highlight <- next
                    | None -> ()
            | :? CodeBlock ->
                let first, last = lineRange block

                for index = first to last do
                    styles[index] <- Code
                    code[index] <- true
            | :? HeadingBlock as heading ->
                let first, last = lineRange heading

                for index = first to last do
                    styles[index] <- Heading

                match heading.Inline |> Option.ofObj with
                | Some content when content.Span.End < content.Span.Start ->
                    // Markdig gives an empty heading an invalid inline span.
                    // Hide only its marker, not earlier source text.
                    hide heading.Span.Start (heading.Span.End + 1)
                | Some content ->
                    hide heading.Span.Start content.Span.Start
                    hide (content.Span.End + 1) (heading.Span.End + 1)

                    for index = first to last do
                        let _, offset, _ = lines[index]

                        if offset > content.Span.End then
                            skipped[index] <- true
                | None -> ()
            | :? QuoteBlock as quote ->
                let first, last = lineRange quote

                for index = first to last do
                    styles[index] <- Quote
                    let line, offset, _ = lines[index]
                    let mutable position = 0

                    while position < line.Length && (line[position] = ' ' || line[position] = '>') do
                        position <- position + 1

                    if line.Substring(0, position).Contains('>') then
                        hide offset (offset + position)

                for child in quote do
                    classify child
            | :? Extensions.Tables.Table as table ->
                let first, last = lineRange table

                let separators (line: string) offset =
                    let pipes = ResizeArray<int>()
                    let mutable index = 0
                    let mutable codeRun = 0

                    while index < line.Length do
                        if line[index] = '\\' && index + 1 < line.Length then
                            index <- index + 2
                        elif line[index] = '`' then
                            let mutable run = 0

                            while index + run < line.Length && line[index + run] = '`' do
                                run <- run + 1

                            if codeRun = 0 then
                                codeRun <- run
                            elif codeRun = run then
                                codeRun <- 0

                            index <- index + run
                        else
                            if line[index] = '|' && codeRun = 0 then
                                pipes.Add(offset + index)

                            index <- index + 1

                    pipes |> Seq.toArray

                let mutable ordinal = -1

                let rows =
                    [ for child in table do
                          match child with
                          | :? Extensions.Tables.TableRow as row ->
                              ordinal <- ordinal + 1

                              // Markdig uses an empty span for a row whose
                              // cells contain no source text.
                              let rowIndex =
                                  if row.Span.End >= row.Span.Start then lineAt row.Span.Start
                                  elif ordinal = 0 then first
                                  else first + ordinal + 1

                              let line, offset, _ = lines[rowIndex]
                              let pipes = separators line offset
                              let leadingPipe = line.TrimStart().StartsWith('|')

                              let fallback column =
                                  let pipe = if leadingPipe then column else column - 1

                                  if pipe >= 0 && pipe < pipes.Length then
                                      pipes[pipe] + 1
                                  else
                                      offset

                              let parts =
                                  [ for column, item in row |> Seq.indexed do
                                        match item with
                                        | :? Extensions.Tables.TableCell as cell ->
                                            if cell.Span.End < cell.Span.Start then
                                                yield "", fallback column
                                            else
                                                let raw =
                                                    source.Substring(
                                                        cell.Span.Start,
                                                        cell.Span.End - cell.Span.Start + 1
                                                    )

                                                let leading = raw.Length - raw.TrimStart().Length
                                                yield raw.Trim(), cell.Span.Start + leading
                                        | _ -> () ]

                              yield rowIndex, parts
                          | _ -> () ]

                let widths =
                    rows
                    |> List.collect (fun (_, parts) ->
                        parts
                        |> List.mapi (fun column (value, position) ->
                            column, lineCells value position markup |> Array.sumBy _.width))
                    |> List.groupBy fst
                    |> List.sortBy fst
                    |> List.map (fun (_, values) -> values |> List.map snd |> List.max)
                    |> List.toArray

                for index = first to last do
                    skipped[index] <- true

                for index, parts in rows do
                    skipped[index] <- false
                    styles[index] <- Table
                    tables[index] <- parts, widths
            | :? LinkReferenceDefinitionGroup as definitions ->
                for child in definitions do
                    let first, last = lineRange child

                    for index = first to last do
                        skipped[index] <- true
            | :? ContainerBlock as container ->
                for child in container do
                    classify child
            | _ -> ()

        for block in parsed do
            classify block

        lines
        |> Array.mapi (fun index (line, offset, hardBreak) ->
            if skipped[index] then
                None
            else
                let cells =
                    match styles[index] with
                    | Table ->
                        let parts, widths = tables[index]
                        tableCells simpleSymbols source parts widths markup
                    | Code ->
                        match tokens[index] with
                        | Some kinds -> codeCells line offset kinds
                        | None -> clusters line offset
                    | _ -> lineCells line offset markup

                Some(
                    cells,
                    hardBreak,
                    code[index] || styles[index] = Table,
                    styles[index],
                    offset,
                    offset + line.Length
                ))
        |> Array.choose id
        |> Array.toList

    let private row entry glyphs hardBreak horizontal style start finish =
        TranscriptRow(entry.id, entry.kind, glyphs, 0, hardBreak, horizontal, style, start, finish)

    let prepareEntry simpleSymbols (entry: TranscriptEntry) =
        if entry.kind = Source then
            let source = entry.text.Split('\n')
            let mutable offset = 0

            // A file preview is highlighted by its content (a diff) or its path.
            let language =
                if CodeHighlight.isDiff entry.text then
                    Some CodeHighlight.diffLanguage
                else
                    CodeHighlight.forPath entry.id

            let mutable highlight = CodeHighlight.Normal

            source
            |> Array.mapi (fun index line ->
                let start = offset
                offset <- offset + line.Length + 1

                let cells =
                    match language with
                    | Some lexer ->
                        let tokens, next = CodeHighlight.line lexer highlight line
                        highlight <- next
                        codeCells line start tokens
                    | None -> clusters line start

                cells, index < source.Length - 1, true, Code, start, start + line.Length)
            |> Array.toList
        elif entry.kind = UserMessage || entry.kind = Shell then
            let lines = entry.text.Split('\n')
            let mutable offset = 0

            lines
            |> Array.mapi (fun index line ->
                let start = offset
                offset <- offset + line.Length + 1
                clusters line start, index < lines.Length - 1, false, Prose, start, start + line.Length)
            |> Array.toList
        else
            classifyLines simpleSymbols entry.text

    // Capture values here rather than the mutable update workspace.
    let prepareCached simpleSymbols (entry: TranscriptEntry) =
        TranscriptPrepared(entry.text, fun () -> prepareEntry simpleSymbols entry)

    let private preparePlainTail (entry: TranscriptEntry) =
        TranscriptPrepared(entry.text, fun () -> [ clusters entry.text 0, false, false, Prose, 0, entry.text.Length ])

    let private bodyIndent width kind =
        match kind with
        | Tool
        | Reasoning when width >= 6 -> 4
        | Tool
        | Reasoning
        | UserMessage
        | AssistantMessage when width >= 4 -> 2
        | _ -> 0

    let private decoration text =
        clusters text 0
        |> Array.map (fun cell ->
            { cell with
                copyText = ""
                sourceStart = -1
                sourceEnd = -1 })
        |> TranscriptSlice.Direct

    let private headerRows simpleSymbols width (entry: TranscriptEntry) showDisclosure =
        if String.IsNullOrWhiteSpace entry.label then
            []
        else
            let inset =
                if (entry.kind = Tool || entry.kind = Reasoning) && width >= 4 then
                    2
                else
                    0

            let width = max 1 (width - inset)
            let padding = decoration (String.replicate inset " ")

            let marker =
                if showDisclosure then
                    if entry.expanded then
                        if simpleSymbols then "[-] " else "▾ "
                    else if simpleSymbols then
                        "[+] "
                    else
                        "▸ "
                else
                    ""

            let markerCells =
                clusters marker 0
                |> Array.map (fun cell ->
                    { cell with
                        copyText = ""
                        sourceStart = -1
                        sourceEnd = -1 })

            let labelCells = summaryGlyphs simpleSymbols width marker entry
            let cells = Array.append markerCells labelCells
            let rows = ResizeArray<TranscriptRow>()
            let mutable first = 0
            let mutable columns = 0

            let add finish =
                rows.Add(
                    (row entry (TranscriptSlice.Direct cells[first .. finish - 1]) true false DetailHeader -1 -1)
                        .WithPrefix
                        padding
                )

                first <- finish
                columns <- 0

            for index = 0 to cells.Length - 1 do
                if columns > 0 && columns + cells[index].width > width then
                    add index

                columns <- columns + cells[index].width

            if first < cells.Length then
                add cells.Length

            rows |> Seq.toList


    let private omissionRow simpleSymbols width entry label =
        let label =
            if label = "Recent output" && width < 13 then
                "Recent"
            elif TextWidth.measure label > width then
                if width < 6 then "…" else "…more"
            else
                label

        let label = if simpleSymbols then label.Replace("…", "...") else label

        let label =
            if label.Length > width then
                label.Substring(0, width)
            else
                label

        let cells =
            clusters label 0
            |> Array.map (fun cell ->
                { cell with
                    sourceStart = -1
                    sourceEnd = -1 })

        row entry (TranscriptSlice.Direct cells) true false Omission -1 -1


    let layoutPrepared simpleSymbols width (entry: TranscriptEntry) (prepared: TranscriptPrepared) =
        let width = max 1 (width - bodyIndent width entry.kind)

        let rendered = ResizeArray<TranscriptRow>()

        let lines = prepared.Geometry

        for lineIndex = 0 to lines.Length - 1 do
            let cells, hardBreak, horizontal, style, start, finish = lines[lineIndex]

            let glyphs () = prepared.Glyphs lineIndex

            let slice first count =
                TranscriptSlice(cells, first, count, glyphs)

            if horizontal then
                rendered.Add(row entry (slice 0 cells.Length) hardBreak true style start finish)
            else
                let mutable first = 0
                let mutable columns = 0
                let mutable lastSpace = -1

                let flush ending breakAfter =
                    let count = ending - first
                    let sourceStart = if count = 0 then start else cells[first].sourceStart
                    let sourceEnd = if count = 0 then finish else cells[ending - 1].sourceEnd

                    let content = slice first count

                    rendered.Add(row entry content breakAfter false style sourceStart sourceEnd)

                    first <- ending

                for index = 0 to cells.Length - 1 do
                    let cell = cells[index]

                    if columns > 0 && columns + cell.width > width then
                        let breakAt = lastSpace + 1

                        let ending =
                            if breakAt > first + 1 && breakAt < index then
                                breakAt
                            else
                                index

                        flush ending false
                        columns <- 0
                        lastSpace <- -1

                        for retained = first to index - 1 do
                            columns <- columns + cells[retained].width

                            if cells[retained].IsSpace then
                                lastSpace <- retained

                    columns <- columns + cell.width

                    if cell.IsSpace then
                        lastSpace <- index

                flush cells.Length hardBreak

        let body =
            if (entry.kind = Tool || entry.kind = Reasoning) && entry.text = "" then
                []
            else
                rendered |> Seq.toList

        let header =
            if entry.kind = Tool || entry.kind = Reasoning then
                []
            else
                headerRows simpleSymbols width entry (entry.kind = Shell)

        let notice = omissionRow simpleSymbols width entry

        if entry.kind = Shell && not entry.expanded then
            if String.IsNullOrEmpty entry.text then
                header
            else
                // The bounded preview shows a live tail or a completed
                // head and tail. The full literal output remains in text.
                let channel = notice (if entry.complete then "Output" else "Recent output")

                if body.Length <= 5 then
                    header @ [ channel ] @ body
                elif entry.complete then
                    header
                    @ [ channel ]
                    @ (body |> List.take 2)
                    @ [ notice "… output omitted (expand)" ]
                    @ (body |> List.skip (body.Length - 2))
                else
                    header @ [ channel ] @ (body |> List.skip (body.Length - 5))
        else
            header @ body

    // Cache the full body so streaming appends reuse geometry. Apply the display
    // limit afterwards, including when an append first crosses the limit.
    let presentRows simpleSymbols width (entry: TranscriptEntry) body =
        let indent = bodyIndent width entry.kind
        let continuation = decoration (String.replicate indent " ")

        let withIndent first rows =
            rows
            |> List.mapi (fun index (row: TranscriptRow) -> row.WithPrefix(if index = 0 then first else continuation))

        if entry.kind = Tool || entry.kind = Reasoning then
            let limited = List.length body > 20
            let header = headerRows simpleSymbols width entry limited

            let first =
                if entry.kind = Tool && indent = 4 then
                    decoration (if simpleSymbols then "  | " else "  └ ")
                else
                    continuation

            let visible =
                if limited && not entry.expanded then
                    List.take 20 body
                else
                    body

            let rendered = withIndent first visible

            if limited && not entry.expanded then
                let hidden = List.length body - 20
                let noun = if hidden = 1 then "line" else "lines"

                header
                @ rendered
                @ [ (omissionRow simpleSymbols (width - indent) entry (sprintf "… %d more %s (expand)" hidden noun))
                        .WithPrefix
                        continuation ]
            else
                header @ rendered
        elif entry.kind = UserMessage then
            let first = if indent = 0 then continuation else decoration "> "
            let padding = row entry (TranscriptSlice.Direct [||]) true false InputPadding -1 -1

            // Delivery labels remain above the literal input; only its body gets a prompt.
            let headers, content = body |> List.partition (fun row -> row.style = DetailHeader)
            headers @ [ padding ] @ withIndent first content @ [ padding ]
        elif entry.kind = AssistantMessage then
            let first =
                if indent = 0 then
                    continuation
                else
                    decoration (if simpleSymbols then "* " else "• ")

            withIndent first body
        else
            body

    let private minOption left right =
        match left, right with
        | Some a, Some b -> Some(min a b)
        | Some value, None
        | None, Some value -> Some value
        | None, None -> None

    let private containsLabel labels label =
        labels
        |> List.exists (fun existing -> String.Equals(existing, label, StringComparison.OrdinalIgnoreCase))

    let private plainTailInfo (source: string) =
        let mutable index = 0
        let mutable plain = true

        while plain && index < source.Length do
            let value = source[index]

            if value < char 128 then
                plain <- value <> '\t' && (Char.IsLetterOrDigit value || value = ' ')
            else
                let category = Char.GetUnicodeCategory value

                plain <-
                    category <> UnicodeCategory.Control
                    && category <> UnicodeCategory.LineSeparator
                    && category <> UnicodeCategory.ParagraphSeparator

            index <- index + 1

        plain <- plain && (source.Length = 0 || source[0] <> ' ')

        if not plain then
            None
        else
            let mutable offset = 0
            let mutable lastElementStart = -1

            while offset < source.Length do
                lastElementStart <- offset
                offset <- offset + StringInfo.GetNextTextElementLength(source, offset)

            Some lastElementStart

    let private plainTailText (source: string) =
        source
        |> Seq.forall (fun value ->
            if value < char 128 then
                value <> '\t' && (Char.IsLetterOrDigit value || value = ' ')
            else
                let category = Char.GetUnicodeCategory value

                category <> UnicodeCategory.Control
                && category <> UnicodeCategory.LineSeparator
                && category <> UnicodeCategory.ParagraphSeparator)
        && not (source.Contains('\r') || source.Contains('\n'))

    let private closesFence marker minimumLength (line: string) =
        let mutable index = 0

        while index < line.Length && index < 4 && line[index] = ' ' do
            index <- index + 1

        if index > 3 then
            false
        else
            let start = index

            while index < line.Length && line[index] = marker do
                index <- index + 1

            let length = index - start

            length >= minimumLength
            && (line.Substring index |> Seq.forall (fun value -> value = ' ' || value = '\t'))

    let private plainFenceTail (source: string) =
        if source.Contains('\r') then
            false
        else
            let firstNewline = source.IndexOf('\n')

            if firstNewline < 0 then
                false
            else
                let opening = source.Substring(0, firstNewline)
                let mutable index = 0

                while index < opening.Length && index < 4 && opening[index] = ' ' do
                    index <- index + 1

                if
                    index > 3
                    || index >= opening.Length
                    || (opening[index] <> '`' && opening[index] <> '~')
                then
                    false
                else
                    let marker = opening[index]
                    let runStart = index

                    while index < opening.Length && opening[index] = marker do
                        index <- index + 1

                    let markerCount = index - runStart
                    let info = opening.Substring index

                    if
                        markerCount < 3
                        || (marker = '`' && info.Contains(marker))
                        || (CodeHighlight.language info |> Option.isSome)
                    then
                        false
                    else
                        let mutable lineStart = firstNewline + 1
                        let mutable closed = false

                        while lineStart <= source.Length && not closed do
                            let lineEnd = source.IndexOf('\n', lineStart)
                            let finish = if lineEnd < 0 then source.Length else lineEnd
                            closed <- closesFence marker markerCount (source.Substring(lineStart, finish - lineStart))

                            if lineEnd < 0 then
                                lineStart <- source.Length + 1
                            else
                                lineStart <- lineEnd + 1

                        not closed

    let private createParsedAppendState (source: string) =
        let parsed = Markdown.Parse(source, TranscriptMarkdown.pipeline)
        let blocks = parsed |> Seq.toArray
        let lines = splitLines source |> List.toArray
        let offsets = lines |> Array.map (fun (_, offset, _) -> offset)
        let ignored = Array.create source.Length false
        let labels = ResizeArray<string>()
        let labelSet = HashSet<string>(StringComparer.OrdinalIgnoreCase)
        let mutable referenceDefinitionStart = None

        let lineAt position =
            let mutable low = 0
            let mutable high = offsets.Length - 1
            let mutable result = 0

            while low <= high do
                let middle = (low + high) / 2

                if offsets[middle] <= position then
                    result <- middle
                    low <- middle + 1
                else
                    high <- middle - 1

            result

        let blockStart (block: Block) =
            if offsets.Length = 0 then
                0
            else
                offsets[lineAt (max 0 block.Span.Start)]

        // Ranges use an exclusive end. Markdig spans have an inclusive End.
        let markSpan start finish =
            for index = max 0 start to min source.Length finish - 1 do
                ignored[index] <- true

        let markCodeLines (block: Block) =
            if lines.Length > 0 then
                let first = lineAt (max 0 block.Span.Start)
                let last = lineAt (max 0 (blockEnd block))

                for index = first to last do
                    let line, offset, _ = lines[index]
                    markSpan offset (offset + line.Length)

        let rec walkInline (item: Inline) =
            match item with
            | :? LinkInline as link ->
                // Resolved inline and reference links cannot be affected by an
                // appended definition, so their brackets are not candidates.
                markSpan link.Span.Start (link.Span.End + 1)

                for child in link do
                    walkInline child
            | :? CodeInline as code -> markSpan code.Span.Start (code.Span.End + 1)
            | :? ContainerInline as container ->
                for child in container do
                    walkInline child
            | _ -> ()

        let rec walkBlock rootStart (block: Block) =
            match block with
            | :? FencedCodeBlock
            | :? CodeBlock -> markCodeLines block
            | :? LinkReferenceDefinition as definition ->
                markSpan definition.Span.Start (definition.Span.End + 1)
                referenceDefinitionStart <- minOption referenceDefinitionStart (Some rootStart)

                definition.Label
                |> Option.ofObj
                |> Option.iter (fun label ->
                    if labelSet.Add label then
                        labels.Add label)
            | :? LinkReferenceDefinitionGroup as definitions ->
                for child in definitions do
                    walkBlock rootStart child
            | :? LeafBlock as leaf ->
                leaf.Inline
                |> Option.ofObj
                |> Option.iter (fun inlineBlock ->
                    for child in inlineBlock do
                        walkInline child)
            | :? ContainerBlock as container ->
                for child in container do
                    walkBlock rootStart child
            | _ -> ()

        for block in blocks do
            walkBlock (blockStart block) block

        // Store the root block start rather than the '[' offset: a reference can
        // change formatting throughout its paragraph or enclosing list/quote.
        let mutable firstReferenceBlock = None
        let mutable index = 0

        while firstReferenceBlock.IsNone && index < source.Length do
            if source[index] = '[' && not ignored[index] then
                let mutable slashes = 0
                let mutable previous = index - 1

                while previous >= 0 && source[previous] = '\\' do
                    slashes <- slashes + 1
                    previous <- previous - 1

                if slashes % 2 = 0 then
                    let root =
                        blocks
                        |> Array.tryFind (fun block -> block.Span.Start <= index && block.Span.End >= index)
                        |> Option.map blockStart
                        |> Option.defaultValue 0

                    firstReferenceBlock <- Some root

            index <- index + 1

        let stablePrefix =
            if blocks.Length = 0 then
                0
            else
                let last = blocks[blocks.Length - 1]

                match last with
                | :? FencedCodeBlock as fence when
                    fence.ClosingFencedCharCount > 0
                    && source.EndsWith("\n", StringComparison.Ordinal)
                    ->
                    source.Length
                | _ when
                    source.EndsWith("\n\n", StringComparison.Ordinal)
                    && not (last :? ContainerBlock)
                    && not (last :? HtmlBlock)
                    ->
                    source.Length
                | _ -> blockStart last

        { stablePrefix = stablePrefix
          firstReferenceBlock = firstReferenceBlock
          referenceDefinitionStart = referenceDefinitionStart
          referenceLabels = labels |> Seq.toList
          plainTail = false
          trailingElementStart = -1
          fenceTail = false }

    let createAppendState (source: string) =
        if plainFenceTail source then
            { stablePrefix = 0
              firstReferenceBlock = None
              referenceDefinitionStart = None
              referenceLabels = []
              plainTail = false
              trailingElementStart = -1
              fenceTail = true }
        else
            match plainTailInfo source with
            | Some trailingElementStart ->
                { stablePrefix = 0
                  firstReferenceBlock = None
                  referenceDefinitionStart = None
                  referenceLabels = []
                  plainTail = true
                  trailingElementStart = trailingElementStart
                  fenceTail = false }
            | None -> createParsedAppendState source

    let private plainAppendState (source: string) =
        if plainTailText source then
            let mutable offset = 0
            let mutable trailingElementStart = -1

            while offset < source.Length do
                trailingElementStart <- offset
                offset <- offset + StringInfo.GetNextTextElementLength(source, offset)

            { stablePrefix = 0
              firstReferenceBlock = None
              referenceDefinitionStart = None
              referenceLabels = []
              plainTail = true
              trailingElementStart = trailingElementStart
              fenceTail = false }
        else
            { stablePrefix = 0
              firstReferenceBlock = None
              referenceDefinitionStart = None
              referenceLabels = []
              plainTail = false
              trailingElementStart = -1
              fenceTail = false }

    let layoutAppended
        simpleSymbols
        width
        (before: TranscriptEntry)
        (beforeState: TranscriptAppendState)
        (sourceChange: TranscriptSourceChange option)
        (previous: TranscriptRow list)
        (entry: TranscriptEntry)
        =
        let samePresentation =
            before.id = entry.id
            && before.kind = entry.kind
            && before.summary = entry.summary
            && before.expanded = entry.expanded
            && before.target = entry.target

        let appendedText =
            match sourceChange with
            | Some(TranscriptSourceChange.Append(previousLength, suffix)) when
                previousLength = before.text.Length
                && entry.text.Length = previousLength + suffix.Length
                ->
                suffix
            | Some TranscriptSourceChange.Unknown -> ""
            // A frame may consume several deferred transitions. The latest
            // proof then starts after the cached layout; validate that older
            // prefix once before reusing its geometry.
            | _ when entry.text.StartsWith(before.text, StringComparison.Ordinal) ->
                entry.text.Substring before.text.Length
            | _ -> ""

        let plainAppend = beforeState.plainTail && plainTailText appendedText

        let fenceAppend =
            beforeState.fenceTail
            && before.text.Length > 0
            && before.text[before.text.Length - 1] >= ' '
            && before.text[before.text.Length - 1] < char 127
            && appendedText.Length > 0
            && not (
                appendedText.Contains('\r')
                || appendedText.Contains('\n')
                || appendedText.Contains('\t')
                || appendedText.Contains('`')
                || appendedText.Contains('~')
            )
            && (appendedText
                |> Seq.forall (fun value -> value < char 128 && not (Char.IsControl value)))

        let plainCut =
            if plainAppend then
                previous
                |> List.fold
                    (fun candidate row ->
                        if
                            row.sourceStart >= 0
                            && row.sourceStart <= beforeState.trailingElementStart
                            && row.sourceEnd > beforeState.trailingElementStart
                        then
                            Some row.sourceStart
                        else
                            candidate)
                    None
            else
                None

        let initialCut =
            match plainCut with
            | Some cut -> cut
            | None -> beforeState.stablePrefix

        if
            before.complete
            || not samePresentation
            || before.kind = Source
            || before.kind = UserMessage
            || before.kind = Shell
            || before.text.Contains('\r')
            || entry.text.Contains('\r')
            || (beforeState.plainTail && not plainAppend)
            || (beforeState.stablePrefix = 0 && not plainAppend && not fenceAppend)
            || appendedText.Length = 0
            || (plainAppend && plainCut.IsNone)
        then
            None
        elif fenceAppend then
            match previous |> List.tryLast with
            | Some last when
                last.entryId = entry.id
                && last.sourceStart >= 0
                && last.sourceEnd = before.text.Length
                && last.horizontal
                && last.style = Code
                ->
                let updated = last.AppendCode(appendedText, entry.text.Length)
                let retained = previous |> List.take (List.length previous - 1)

                Some(
                    retained @ [ updated ],
                    { beforeState with
                        trailingElementStart = -1 }
                )
            | _ -> None
        else
            let suffixEntry =
                { entry with
                    summary = TranscriptSummary.plain ""
                    text = entry.text.Substring initialCut }

            // This is bounded by the unstable tail, not the original transcript.
            // It deliberately stores only the compact summary below.
            let suffixState =
                if plainAppend then
                    plainAppendState suffixEntry.text
                else
                    createAppendState suffixEntry.text

            let addedDefinition =
                suffixState.referenceLabels
                |> List.exists (fun label -> not (containsLabel beforeState.referenceLabels label))

            let referenceCut =
                match addedDefinition, beforeState.firstReferenceBlock, suffixState.firstReferenceBlock with
                | true, Some candidate, _ ->
                    Some(min candidate (defaultArg beforeState.referenceDefinitionStart candidate))
                | _, _, Some _ when not beforeState.referenceLabels.IsEmpty -> beforeState.referenceDefinitionStart
                | _ -> None

            let cut = min initialCut (defaultArg referenceCut initialCut)

            if cut = 0 then
                None
            else
                let suffixEntry =
                    { suffixEntry with
                        text = entry.text.Substring cut }

                let suffixPrepared =
                    if plainAppend then
                        preparePlainTail suffixEntry
                    else
                        prepareCached simpleSymbols suffixEntry

                let retained =
                    previous
                    |> List.takeWhile (fun row ->
                        row.sourceStart < 0 || (row.sourceStart < cut && row.sourceEnd <= cut))

                let shifted =
                    layoutPrepared simpleSymbols width suffixEntry suffixPrepared
                    |> List.map (fun row -> row.Shift cut)

                let finalSuffixState =
                    if cut = beforeState.stablePrefix then suffixState
                    elif plainAppend then plainAppendState suffixEntry.text
                    else createAppendState suffixEntry.text

                let retainedCandidate =
                    beforeState.firstReferenceBlock |> Option.filter (fun start -> start < cut)

                let tailCandidate = finalSuffixState.firstReferenceBlock |> Option.map ((+) cut)

                let retainedDefinition =
                    beforeState.referenceDefinitionStart |> Option.filter (fun start -> start < cut)

                let tailDefinition =
                    finalSuffixState.referenceDefinitionStart |> Option.map ((+) cut)

                let mergedLabels =
                    beforeState.referenceLabels
                    @ (finalSuffixState.referenceLabels
                       |> List.filter (fun label -> not (containsLabel beforeState.referenceLabels label)))

                let nextState =
                    { stablePrefix = cut + finalSuffixState.stablePrefix
                      firstReferenceBlock = minOption retainedCandidate tailCandidate
                      referenceDefinitionStart = minOption retainedDefinition tailDefinition
                      referenceLabels = mergedLabels
                      plainTail = plainAppend
                      fenceTail = false
                      trailingElementStart =
                        if plainAppend then
                            cut + finalSuffixState.trailingElementStart
                        else
                            -1 }

                Some(retained @ shifted, nextState)


/// Immutable reading snapshot. Layout rows and their cache are derived values.
type private TranscriptSnapshot =
    { entries: TranscriptEntry list
      entryIndex: Map<string, TranscriptEntry>
      entryOrder: Map<string, int>
      rowIndex: IReadOnlyDictionary<string, struct (int * int)>
      cache: Map<string, TranscriptEntry * int * TranscriptPrepared * TranscriptRow list * Lazy<TranscriptAppendState>>
      rows: TranscriptRow array
      simpleSymbols: bool
      width: int
      height: int
      top: int
      follow: bool
      anchor: TranscriptPosition option
      selection: TranscriptSelection option
      cursor: TranscriptPosition option
      keyboardSelecting: bool
      horizontal: int
      layoutDirty: bool
      sourceChange: (string -> TranscriptSourceChange) option }

module private TranscriptSnapshot =
    let empty =
        { entries = []
          entryIndex = Map.empty
          entryOrder = Map.empty
          rowIndex = Dictionary<string, struct (int * int)>()
          cache = Map.empty
          rows = [||]
          simpleSymbols = false
          width = 80
          height = 20
          top = 0
          follow = true
          anchor = None
          selection = None
          cursor = None
          keyboardSelecting = false
          horizontal = 0
          layoutDirty = true
          sourceChange = None }

/// A short-lived update workspace; it never escapes a state transition.
type private TranscriptUpdate(snapshot: TranscriptSnapshot) =
    let mutable entries = snapshot.entries
    let mutable entryIndex = snapshot.entryIndex
    let mutable entryOrder = snapshot.entryOrder
    let mutable rowIndex = snapshot.rowIndex
    let mutable cache = snapshot.cache
    let mutable rows = snapshot.rows
    let mutable simpleSymbols = snapshot.simpleSymbols
    let mutable width = snapshot.width
    let mutable height = snapshot.height
    let mutable top = snapshot.top
    let mutable follow = snapshot.follow
    let mutable anchor = snapshot.anchor
    let mutable selection = snapshot.selection
    let mutable cursor = snapshot.cursor
    let mutable keyboardSelecting = snapshot.keyboardSelecting
    let mutable horizontal = snapshot.horizontal
    let mutable layoutDirty = snapshot.layoutDirty
    let mutable sourceChange = snapshot.sourceChange

    let findEntry id = entryIndex.TryFind id

    let rowPosition (row: TranscriptRow) =
        if row.sourceStart < 0 then
            TranscriptPosition.Summary
                { entryId = row.entryId
                  offset = row.FirstSource |> Option.defaultValue 0 }
        else
            TranscriptPosition.Text
                { entryId = row.entryId
                  offset = row.FirstSource |> Option.defaultValue row.sourceStart }

    let entryRows id =
        match rowIndex.TryGetValue id with
        | true, struct (first, count) -> ArraySegment(rows, first, count)
        | _ -> ArraySegment.Empty

    let findRow (position: TranscriptPosition) =
        match rowIndex.TryGetValue position.EntryId with
        | false, _ -> None
        | true, struct (first, count) ->
            let mutable found = None
            let mutable header = None
            let mutable index = first

            while index < first + count && found.IsNone do
                let row = rows[index]

                if row.style = DetailHeader then
                    header <- Some index

                match position with
                | TranscriptPosition.Summary source when
                    row.style = DetailHeader
                    && (row.cells
                        |> List.exists (fun cell ->
                            cell.sourceStart <= source.offset && source.offset <= cell.sourceEnd))
                    ->
                    found <- Some index
                | TranscriptPosition.Text source when
                    row.sourceStart >= 0
                    && row.sourceStart <= source.offset
                    && row.sourceEnd >= source.offset
                    ->
                    found <- Some index
                | _ -> ()

                index <- index + 1

            found |> Option.orElse header

    let relayout () =
        if layoutDirty then
            // Retire removed entries once per presented revision, not once
            // for each source notification in a burst.
            let ids = entries |> List.map _.id |> Set.ofList
            cache <- cache |> Map.filter (fun id _ -> ids.Contains id)

            let oldAnchor =
                if top >= 0 && top < rows.Length then
                    Some(rowPosition rows[top])
                else
                    anchor

            rows <-
                entries
                |> List.mapFold
                    (fun previous entry ->
                        let rendered =
                            match cache.TryFind entry.id with
                            | Some(old, cachedWidth, _, rendered, _) when old = entry && cachedWidth = width ->
                                rendered
                            | cached ->
                                let prepared, appendState =
                                    match cached with
                                    | Some(old, _, prepared, _, appendState) when
                                        old.text = entry.text && old.kind = entry.kind
                                        ->
                                        prepared, appendState
                                    | _ ->
                                        TranscriptLayout.prepareCached simpleSymbols entry,
                                        lazy (TranscriptLayout.createAppendState entry.text)

                                let incremental =
                                    match cached with
                                    | Some(old, cachedWidth, _, rendered, oldAppendState) when
                                        cachedWidth = width
                                        && not old.complete
                                        && old.kind <> Source
                                        && old.kind <> UserMessage
                                        && old.kind <> Shell
                                        ->
                                        TranscriptLayout.layoutAppended
                                            simpleSymbols
                                            width
                                            old
                                            oldAppendState.Value
                                            (sourceChange |> Option.map (fun transition -> transition entry.id))
                                            rendered
                                            entry
                                    | _ -> None

                                let rendered, appendState =
                                    match incremental with
                                    | Some(rendered, nextState) -> rendered, lazy nextState
                                    | None ->
                                        TranscriptLayout.layoutPrepared simpleSymbols width entry prepared, appendState

                                cache <- cache.Add(entry.id, (entry, width, prepared, rendered, appendState))
                                rendered

                        let rendered = TranscriptLayout.presentRows simpleSymbols width entry rendered

                        let conversationBlock (item: TranscriptEntry) =
                            match item.kind with
                            | AssistantMessage
                            | UserMessage
                            | Tool
                            | Reasoning -> true
                            | _ -> false

                        let spaced =
                            match previous, rendered with
                            | Some prior, first :: _ when
                                conversationBlock entry
                                || conversationBlock prior
                                || (not (String.IsNullOrWhiteSpace entry.label)
                                    && not (String.IsNullOrWhiteSpace prior.label))
                                ->
                                first.Spacer() :: rendered
                            | _ -> rendered

                        spaced, Some entry)
                    None
                |> fst
                |> List.concat
                |> List.toArray

            let index = Dictionary<string, struct (int * int)>()

            for row = 0 to rows.Length - 1 do
                let id = rows[row].entryId

                match index.TryGetValue id with
                | true, struct (first, count) -> index[id] <- struct (first, count + 1)
                | _ -> index[id] <- struct (row, 1)

            rowIndex <- index

            if follow then
                top <- max 0 (rows.Length - height)
            else
                top <- oldAnchor |> Option.bind findRow |> Option.defaultValue top
                top <- min top (max 0 (rows.Length - height))

            layoutDirty <- false
            sourceChange <- None

    let textOf (entry: TranscriptEntry) region =
        match region with
        | TranscriptRegion.Summary -> TranscriptLayout.summarySource entry
        | TranscriptRegion.Body -> entry.text

    let regionOf =
        function
        | TranscriptPosition.Summary _ -> TranscriptRegion.Summary
        | TranscriptPosition.Text _ -> TranscriptRegion.Body

    let textPosition =
        function
        | TranscriptPosition.Summary value
        | TranscriptPosition.Text value -> value

    let atRegion region position =
        match region with
        | TranscriptRegion.Summary -> TranscriptPosition.Summary position
        | TranscriptRegion.Body -> TranscriptPosition.Text position

    let sourcePosition (position: TranscriptPosition) =
        findEntry position.EntryId
        |> Option.map (fun entry ->
            let source = textOf entry (regionOf position)
            let value = textPosition position

            atRegion
                (regionOf position)
                { value with
                    offset = max 0 (min source.Length value.offset) })

    let validPosition (position: TranscriptPosition) =
        findEntry position.EntryId
        |> Option.exists (fun entry ->
            match position with
            | TranscriptPosition.Summary source ->
                let summary = TranscriptLayout.summarySource entry
                summary <> "" && source.offset >= 0 && source.offset <= summary.Length
            | TranscriptPosition.Text source -> source.offset >= 0 && source.offset <= entry.text.Length)

    let captureSelection (anchor: TranscriptPosition) (active: TranscriptPosition) =
        match sourcePosition anchor, sourcePosition active with
        | Some anchor, Some active ->
            let a, b = entryOrder[anchor.EntryId], entryOrder[active.EntryId]

            let order (position: TranscriptPosition) =
                entryOrder[position.EntryId],
                (if regionOf position = TranscriptRegion.Summary then
                     0
                 else
                     1),
                position.Offset

            let first, last =
                if order anchor <= order active then
                    anchor, active
                else
                    active, anchor

            let spans =
                entries
                |> List.skip (min a b)
                |> List.take (abs (a - b) + 1)
                |> List.collect (fun entry ->
                    [ TranscriptRegion.Summary; TranscriptRegion.Body ]
                    |> List.collect (fun region ->
                        let source = textOf entry region
                        let candidate = atRegion region { entryId = entry.id; offset = 0 }

                        if
                            source = ""
                            || order candidate > order last
                            || order candidate < (entryOrder[first.EntryId],
                                                  (if regionOf first = TranscriptRegion.Summary then 0 else 1),
                                                  0)
                        then
                            []
                        else
                            let start =
                                if entry.id = first.EntryId && region = regionOf first then
                                    first.Offset
                                else
                                    0

                            let finish =
                                if entry.id = last.EntryId && region = regionOf last then
                                    last.Offset
                                else
                                    source.Length

                            if start >= finish then
                                []
                            else
                                let visibleSummary =
                                    if region = TranscriptRegion.Summary then
                                        entryRows entry.id
                                        |> Seq.filter (fun row -> row.style = DetailHeader)
                                        |> Seq.collect _.cells
                                        |> Seq.filter (fun cell ->
                                            cell.sourceStart >= start && cell.sourceEnd <= finish)
                                        |> Seq.toList
                                    else
                                        []

                                let intervals =
                                    if
                                        region = TranscriptRegion.Body
                                        && (entry.kind = Tool || entry.kind = Reasoning || entry.kind = Shell)
                                        && not entry.expanded
                                    then
                                        entryRows entry.id
                                        |> Seq.filter (fun row -> row.sourceStart >= 0)
                                        |> Seq.map (fun row -> row.sourceStart, row.sourceEnd)
                                        |> Seq.fold
                                            (fun collected (lo, hi) ->
                                                match collected with
                                                | (priorLo, priorHi) :: rest when lo <= priorHi + 1 ->
                                                    (priorLo, max priorHi hi) :: rest
                                                | _ -> (lo, hi) :: collected)
                                            []
                                        |> List.rev
                                    else
                                        [ 0, source.Length ]

                                intervals
                                |> List.choose (fun (lo, hi) ->
                                    let lo = max start lo
                                    let hi = min finish hi

                                    if lo >= hi then
                                        None
                                    else
                                        Some
                                            { entryId = entry.id
                                              region = region
                                              start = lo
                                              finish = hi
                                              source = source
                                              visibleRanges =
                                                if region = TranscriptRegion.Summary then
                                                    visibleSummary
                                                    |> List.map (fun cell -> cell.sourceStart, cell.sourceEnd)
                                                else
                                                    []
                                              displayCopy =
                                                if region = TranscriptRegion.Summary then
                                                    visibleSummary |> List.map _.copyText |> String.concat "" |> Some
                                                else
                                                    None
                                              observedLength = source.Length
                                              appendedFragments = []
                                              trailingElement = None })))

            Some
                { anchor = anchor
                  active = active
                  spans = spans }
        | _ -> None

    let trailingElement (text: string) =
        let mutable offset = 0
        let mutable last = 0

        while offset < text.Length do
            last <- offset
            offset <- offset + StringInfo.GetNextTextElementLength(text, offset)

        if last < text.Length then
            Some(text.Substring last)
        else
            None

    let appendSelectionSource (span: SelectedSpan) previousLength (suffix: string) =
        if previousLength <> span.observedLength then
            None
        else
            let mutable finish = span.finish
            let mutable nextTrailingElement = None

            if suffix.Length > 0 && span.finish = previousLength && previousLength > 0 then
                let oldTrailing =
                    span.trailingElement
                    |> Option.orElseWith (fun () -> trailingElement span.source)

                match oldTrailing with
                | Some oldElement ->
                    let joined = oldElement + suffix
                    let oldBoundary = oldElement.Length
                    let boundary = TranscriptMarkdown.snap joined oldBoundary

                    if boundary < oldBoundary then
                        let elementEnd = boundary + StringInfo.GetNextTextElementLength(joined, boundary)
                        finish <- previousLength + max 0 (elementEnd - oldBoundary)

                    if finish = previousLength + suffix.Length then
                        nextTrailingElement <- trailingElement joined
                | None -> ()

            Some
                { span with
                    finish = finish
                    observedLength = previousLength + suffix.Length
                    appendedFragments =
                        if suffix.Length = 0 then
                            span.appendedFragments
                        else
                            suffix :: span.appendedFragments
                    trailingElement = nextTrailingElement }

    let matchesObservedSource (candidate: string) (span: SelectedSpan) =
        if
            candidate.Length < span.observedLength
            || span.source.Length > span.observedLength
        then
            false
        else
            let mutable offset = 0

            let mutable matches =
                String.CompareOrdinal(candidate, offset, span.source, 0, span.source.Length) = 0

            offset <- span.source.Length

            for fragment in List.rev span.appendedFragments do
                if matches then
                    matches <-
                        candidate.Length - offset >= fragment.Length
                        && String.CompareOrdinal(candidate, offset, fragment, 0, fragment.Length) = 0

                    offset <- offset + fragment.Length

            matches && offset = span.observedLength

    // Keep the original source snapshot and record trusted append fragments.
    // Unknown transitions use this history for one exact comparison, rather
    // than rebuilding a full source string on each streamed delta.
    let reconcileSelectionWith
        (transition: string -> TranscriptSourceChange)
        (lookup: string -> TranscriptEntry option)
        (summaryLookup: string -> TranscriptEntry option)
        (selected: TranscriptSelection)
        =
        let spans =
            selected.spans
            |> List.choose (fun span ->
                if span.region = TranscriptRegion.Summary then
                    summaryLookup span.entryId
                    |> Option.filter (fun entry -> TranscriptLayout.summarySource entry = span.source)
                    |> Option.map (fun _ -> span)
                else
                    match transition span.entryId with
                    | TranscriptSourceChange.Unchanged -> Some span
                    | TranscriptSourceChange.Append(previousLength, suffix) ->
                        appendSelectionSource span previousLength suffix
                    | TranscriptSourceChange.Unknown ->
                        lookup span.entryId
                        |> Option.filter (fun entry -> matchesObservedSource entry.text span)
                        |> Option.bind (fun entry ->
                            appendSelectionSource span span.observedLength (entry.text.Substring span.observedLength)))

        let validEndpoint (position: TranscriptPosition) =
            match position with
            | TranscriptPosition.Summary value ->
                summaryLookup value.entryId
                |> Option.exists (fun entry ->
                    let summary = TranscriptLayout.summarySource entry
                    summary <> "" && value.offset >= 0 && value.offset <= summary.Length)
            | TranscriptPosition.Text value ->
                match transition value.entryId with
                | TranscriptSourceChange.Unchanged ->
                    findEntry value.entryId
                    |> Option.exists (fun entry -> value.offset >= 0 && value.offset <= entry.text.Length)
                | TranscriptSourceChange.Append(previousLength, _) ->
                    value.offset >= 0 && value.offset <= previousLength
                | TranscriptSourceChange.Unknown ->
                    lookup value.entryId
                    |> Option.exists (fun entry -> value.offset >= 0 && value.offset <= entry.text.Length)

        if
            validEndpoint selected.anchor
            && validEndpoint selected.active
            && spans.Length = selected.spans.Length
        then
            Some { selected with spans = spans }
        else
            None

    let reconcileSelection (selected: TranscriptSelection) =
        reconcileSelectionWith (fun _ -> TranscriptSourceChange.Unknown) findEntry findEntry selected

    let selectedSpans () =
        selection
        |> Option.toList
        |> List.collect _.spans
        |> List.choose (fun span -> findEntry span.entryId |> Option.map (fun entry -> entry, span))

    let extendSelection position =
        selection <- selection |> Option.bind (fun saved -> captureSelection saved.anchor position)

    let keepCursorInHorizontalView () =
        match cursor |> Option.bind findRow with
        | Some index when rows[index].horizontal ->
            let row = rows[index]
            let position = cursor.Value.Offset
            let extent = row.DisplayWidth
            let column, cellWidth = row.ColumnAtSource position
            horizontal <- min horizontal (max 0 (max extent (column + cellWidth) - width))

            if column < horizontal then
                horizontal <- column
            elif column + cellWidth > horizontal + width then
                horizontal <- max 0 (column + cellWidth - width)
        | Some _ -> horizontal <- 0
        | None -> ()

    member _.Entries = entries

    member _.Rows =
        relayout ()
        rows

    member _.VisibleRows =
        relayout ()
        Array.sub rows top (min height (rows.Length - top))

    member _.Top =
        relayout ()
        top

    member _.Follow = follow

    member _.HasNewContent =
        relayout ()
        not follow && top + height < rows.Length

    member _.Selection = selection |> Option.map (fun saved -> saved.anchor, saved.active)

    member _.SelectionRanges =
        selectedSpans ()
        |> List.choose (fun (entry, span) ->
            if span.region = TranscriptRegion.Body then
                Some(entry.id, (span.start, span.finish))
            else
                None)
        |> Map.ofList

    member _.SelectionRegionRanges =
        selectedSpans ()
        |> List.collect (fun (entry, span) ->
            if span.region = TranscriptRegion.Summary then
                span.visibleRanges |> List.map (fun range -> (entry.id, span.region), range)
            else
                [ (entry.id, span.region), (span.start, span.finish) ])

    member _.Cursor = cursor
    member _.KeyboardSelecting = keyboardSelecting
    member _.HorizontalOffset = horizontal

    member _.FocusedEntryId =
        relayout ()

        cursor
        |> Option.map _.EntryId
        |> Option.orElseWith (fun () -> if top < rows.Length then Some rows[top].entryId else None)

    member _.AtStart =
        relayout ()
        top = 0

    member _.Bookmark() =
        relayout ()

        { topAnchor =
            if top < rows.Length then
                Some(rowPosition rows[top])
            else
                anchor
          cursor = cursor
          selection = selection
          follow = follow
          horizontal = horizontal
          keyboardSelecting = keyboardSelecting }

    member _.RestoreBookmark(saved: TranscriptBookmark) =
        relayout ()

        follow <- saved.follow
        horizontal <- saved.horizontal
        cursor <- saved.cursor |> Option.filter validPosition
        selection <- saved.selection |> Option.bind reconcileSelection

        keyboardSelecting <- saved.keyboardSelecting && selection.IsSome

        top <-
            if follow then
                max 0 (rows.Length - height)
            else
                saved.topAnchor
                |> Option.bind findRow
                |> Option.defaultValue top
                |> max 0
                |> min (max 0 (rows.Length - height))

        anchor <-
            if top < rows.Length then
                Some(rowPosition rows[top])
            else
                None

        keepCursorInHorizontalView ()

    member _.SetEntries(next: TranscriptEntry list, ?reconcileSources: bool) =
        if next <> entries then
            let sameOrder =
                List.length next = List.length entries
                && List.forall2
                    (fun (before: TranscriptEntry) (after: TranscriptEntry) -> before.id = after.id)
                    entries
                    next

            entries <- next
            entryIndex <- next |> List.map (fun entry -> entry.id, entry) |> Map.ofList

            if not sameOrder then
                entryOrder <- next |> List.mapi (fun index entry -> entry.id, index) |> Map.ofList

            if defaultArg reconcileSources true then
                selection <- selection |> Option.bind reconcileSelection

            cursor <- cursor |> Option.filter validPosition
            layoutDirty <- true
            sourceChange <- None

    member _.SetSourceChange(change: (string -> TranscriptSourceChange) option) = sourceChange <- change

    member _.ReconcileSourceChanges
        (
            transition: string -> TranscriptSourceChange,
            lookup: string -> TranscriptEntry option,
            summaryLookup: string -> TranscriptEntry option
        ) =
        selection <-
            selection
            |> Option.bind (reconcileSelectionWith transition lookup summaryLookup)

    member _.SetSimpleSymbols(enabled) =
        if simpleSymbols <> enabled then
            simpleSymbols <- enabled
            cache <- Map.empty
            layoutDirty <- true

    member _.Layout(columns, lines) =
        let columns = max 1 columns
        let lines = max 1 lines
        let widthChanged = width <> columns
        let heightChanged = height <> lines

        if widthChanged then
            width <- columns
            layoutDirty <- true

        if heightChanged then
            height <- lines

        if heightChanged && not layoutDirty then
            top <-
                if follow then
                    max 0 (rows.Length - height)
                else
                    min top (max 0 (rows.Length - height))

            anchor <-
                if top < rows.Length then
                    Some(rowPosition rows[top])
                else
                    None

        relayout ()

        if widthChanged then
            keepCursorInHorizontalView ()

    member _.Scroll(delta) =
        relayout ()
        top <- max 0 (min (max 0 (rows.Length - height)) (top + delta))
        follow <- top + height >= rows.Length

        anchor <-
            if top < rows.Length then
                Some(rowPosition rows[top])
            else
                None

    member _.JumpToLatest() =
        relayout ()
        follow <- true
        top <- max 0 (rows.Length - height)

    member _.Reveal(entryId: string) =
        relayout ()

        match
            rows
            |> Array.tryFindIndex (fun row -> row.entryId = entryId && not (row.IsEmpty && row.sourceStart < 0))
        with
        | None -> false
        | Some index ->
            top <- min index (max 0 (rows.Length - height))
            follow <- top + height >= rows.Length
            anchor <- Some(rowPosition rows[top])
            cursor <- Some(rowPosition rows[index])
            keepCursorInHorizontalView ()
            true

    member _.ScrollHorizontal(delta) =
        relayout ()

        let longest =
            rows
            |> Array.skip top
            |> Array.truncate height
            |> Array.filter _.horizontal
            |> Array.fold (fun longest row -> max longest row.DisplayWidth) 0

        horizontal <- max 0 (min (max 0 (longest - width)) (horizontal + delta))

    /// Resolve a link from the displayed cell, not a nearby source offset or trailing blank.
    member _.LinkAt(column, line) =
        relayout ()
        let index = top + line

        if
            column < 0
            || column >= width
            || line < 0
            || line >= height
            || index >= rows.Length
        then
            None
        else
            let row = rows[index]
            let left = if row.horizontal then horizontal else 0

            row.VisibleCells(left, width)
            |> Seq.tryPick (fun (x, cell) ->
                if column >= x && column < x + cell.width && cell.link <> "" then
                    Some cell.link
                else
                    None)

    member _.HitTest(column, line) =
        relayout ()
        let index = top + line

        if index < 0 || index >= rows.Length then
            None
        elif
            rows[index].sourceStart < 0
            && (rows[index].IsEmpty || rows[index].style = Omission)
        then
            None
        elif rows[index].sourceStart < 0 then
            let row = rows[index]
            let cells = row.cells |> List.toArray
            let mutable x = 0
            let mutable hit = None

            for cell in cells do
                if column >= x && column < x + cell.width && cell.sourceStart >= 0 then
                    hit <-
                        Some(
                            TranscriptPosition.Summary
                                { entryId = row.entryId
                                  offset = cell.sourceStart }
                        )

                x <- x + cell.width

            if hit.IsNone && column >= x then
                cells
                |> Array.tryFindBack (fun cell -> cell.sourceEnd >= 0)
                |> Option.map (fun cell ->
                    TranscriptPosition.Summary
                        { entryId = row.entryId
                          offset = cell.sourceEnd })
            else
                hit
        else
            let row = rows[index]
            let target = max 0 (column + if row.horizontal then horizontal else 0)
            let result = row.SourceAtColumn target

            Some(
                TranscriptPosition.Text
                    { entryId = row.entryId
                      offset = result }
            )

    member this.HitTestAfter(column, line) =
        this.HitTest(column, line)
        |> Option.map (function
            | TranscriptPosition.Summary position ->
                match findEntry position.entryId with
                | None -> TranscriptPosition.Summary position
                | Some entry ->
                    let summary = TranscriptLayout.summarySource entry

                    let finish =
                        if position.offset >= summary.Length then
                            summary.Length
                        else
                            position.offset + StringInfo.GetNextTextElementLength(summary, position.offset)

                    TranscriptPosition.Summary { position with offset = finish }
            | TranscriptPosition.Text position ->
                match findEntry position.entryId with
                | None -> TranscriptPosition.Text position
                | Some entry ->
                    let finish =
                        if position.offset >= entry.text.Length then
                            entry.text.Length
                        else
                            position.offset
                            + StringInfo.GetNextTextElementLength(entry.text, position.offset)

                    TranscriptPosition.Text
                        { position with
                            offset = min rows[top + line].sourceEnd finish })

    member _.BeginSelectionAt(position) =
        selection <- captureSelection position position
        cursor <- sourcePosition position
        follow <- false

    member _.ExtendSelectionAt(position) =
        extendSelection position
        cursor <- sourcePosition position

    member this.BeginSelection(position: TextPosition) =
        this.BeginSelectionAt(TranscriptPosition.Text position)

    member this.ExtendSelection(position: TextPosition) =
        this.ExtendSelectionAt(TranscriptPosition.Text position)

    member _.ClearSelection() =
        selection <- None
        keyboardSelecting <- false

    member _.SetCursor(position) =
        cursor <- Some position |> Option.filter validPosition

    member _.ToggleKeyboardSelection() =
        if keyboardSelecting then
            keyboardSelecting <- false
        else
            keyboardSelecting <- true

            if cursor.IsNone && rows.Length > 0 then
                cursor <- Some(rowPosition rows[min top (rows.Length - 1)])

            cursor |> Option.iter (fun pos -> selection <- captureSelection pos pos)

    member _.SelectWord(position: TranscriptPosition) =
        match findEntry position.EntryId with
        | None -> ()
        | Some entry ->
            let source = textOf entry (regionOf position)
            let mutable start = min source.Length (max 0 position.Offset)
            let mutable finish = start

            while start > 0 && Char.IsLetterOrDigit source[start - 1] do
                start <- start - 1

            while finish < source.Length && Char.IsLetterOrDigit source[finish] do
                finish <- finish + 1

            start <- TranscriptMarkdown.snap source start
            finish <- TranscriptMarkdown.snap source finish

            let at offset =
                atRegion
                    (regionOf position)
                    { entryId = position.EntryId
                      offset = offset }

            selection <- captureSelection (at start) (at finish)
            cursor <- Some(at finish)

    member _.HitDisclosure(column, line) =
        relayout ()
        let index = top + line

        if column < 0 || index < 0 || index >= rows.Length then
            None
        else
            let row = rows[index]

            if
                row.style = Omission
                && (row.kind = Tool || row.kind = Reasoning)
                && column < row.DisplayWidth
            then
                Some row.entryId
            elif
                row.style = DetailHeader
                && (row.kind = Tool || row.kind = Reasoning || row.kind = Shell)
            then
                let marker = if simpleSymbols then 4 else 2

                let inset =
                    if (row.kind = Tool || row.kind = Reasoning) && width >= 4 then
                        2
                    else
                        0

                if
                    column >= inset
                    && column < inset + marker
                    && row.VisibleCells(0, width)
                       |> Seq.tryFind (fun (x, _) -> x = inset)
                       |> Option.exists (fun (_, cell) ->
                           cell.sourceStart < 0 && (cell.text = "▸" || cell.text = "▾" || cell.text = "["))
                then
                    Some row.entryId
                else
                    None
            else
                None

    member this.MoveToStart() =
        relayout ()
        follow <- false
        top <- 0

        if rows.Length > 0 then
            cursor <- Some(rowPosition rows[0])
            keepCursorInHorizontalView ()

    member this.MoveToEnd() =
        this.JumpToLatest()

        if rows.Length > 0 then
            let row = rows[rows.Length - 1]

            cursor <-
                Some(
                    if row.sourceEnd < 0 then
                        TranscriptPosition.Summary
                            { entryId = row.entryId
                              offset =
                                (findEntry row.entryId
                                 |> Option.map (fun entry -> (TranscriptLayout.summarySource entry).Length)
                                 |> Option.defaultValue 0) }
                    else
                        TranscriptPosition.Text
                            { entryId = row.entryId
                              offset = row.sourceEnd }
                )

            keepCursorInHorizontalView ()

    member this.MoveHorizontal(delta, extend) =
        relayout ()

        let current =
            cursor
            |> Option.orElseWith (fun () ->
                if rows.Length > 0 then
                    Some(rowPosition rows[min top (rows.Length - 1)])
                else
                    None)

        match current with
        | Some(TranscriptPosition.Summary source) when
            (findEntry source.entryId
             |> Option.exists (fun entry -> source.offset < (TranscriptLayout.summarySource entry).Length || delta < 0))
            ->
            findEntry source.entryId
            |> Option.iter (fun entry ->
                let summary = TranscriptLayout.summarySource entry
                let mutable offset = source.offset

                for _ = 1 to abs delta do
                    if delta > 0 && offset < summary.Length then
                        offset <- offset + StringInfo.GetNextTextElementLength(summary, offset)
                    elif delta < 0 && offset > 0 then
                        offset <- TranscriptMarkdown.snap summary (offset - 1)

                let next = TranscriptPosition.Summary { source with offset = offset }

                if extend || keyboardSelecting then
                    selection <-
                        captureSelection (selection |> Option.map _.anchor |> Option.defaultValue current.Value) next

                cursor <- Some next

                findRow next
                |> Option.iter (fun row ->
                    if row < top then
                        this.Scroll(row - top)
                    elif row >= top + height then
                        this.Scroll(row - top - height + 1)))
        | Some current ->
            let content = entryRows current.EntryId
            let mutable offset = current.Offset

            let mutable header =
                match current with
                | TranscriptPosition.Summary _ -> true
                | _ -> false

            let direction = if delta < 0 then -1 else 1

            for _ = 1 to (if header then max 1 (abs delta) else abs delta) do
                let mutable candidate = None
                let mutable index = if direction < 0 && not header then content.Count - 1 else 0
                let step = if direction < 0 && not header then -1 else 1

                while index >= 0 && index < content.Count && candidate.IsNone do
                    let row = content[index]

                    if row.sourceStart >= 0 then
                        if header then
                            candidate <- row.SourceBoundaries |> Seq.tryHead
                        elif
                            (direction > 0 && row.sourceEnd > offset)
                            || (direction < 0 && row.sourceStart < offset)
                        then
                            candidate <- row.AdjacentSource(offset, direction)

                    index <- index + step

                match candidate with
                | Some next ->
                    offset <- next
                    header <- false
                | None -> ()

            if not header then
                let position =
                    { entryId = current.EntryId
                      offset = offset }

                if extend || keyboardSelecting then
                    selection <-
                        captureSelection
                            (selection |> Option.map _.anchor |> Option.defaultValue current)
                            (TranscriptPosition.Text position)

                cursor <- Some(TranscriptPosition.Text position)
                keepCursorInHorizontalView ()

                findRow (TranscriptPosition.Text position)
                |> Option.iter (fun row ->
                    if row < top then
                        this.Scroll(row - top)
                    elif row >= top + height then
                        this.Scroll(row - top - height + 1))
        | None -> ()

    member this.MoveCursor(delta, extend) =
        relayout ()

        if rows.Length > 0 then
            let current =
                cursor |> Option.defaultValue (rowPosition rows[min top (rows.Length - 1)])

            let row = findRow current |> Option.defaultValue 0
            let next = min (rows.Length - 1) (max 0 (row + delta))
            let position = rowPosition rows[next]

            if extend || keyboardSelecting then
                selection <- captureSelection (selection |> Option.map _.anchor |> Option.defaultValue current) position

            cursor <- Some position
            keepCursorInHorizontalView ()

            if next < top then
                this.Scroll(next - top)
            elif next >= top + height then
                this.Scroll(next - top - height + 1)

    member _.SelectedText =
        relayout ()

        selectedSpans ()
        |> List.map (fun (entry, span) ->
            if span.region = TranscriptRegion.Summary then
                span.displayCopy |> Option.defaultValue ""
            else
                entryRows entry.id
                |> Seq.filter (fun row ->
                    row.sourceStart >= 0
                    && row.sourceEnd >= span.start
                    && row.sourceStart <= span.finish)
                |> Seq.map (fun row ->
                    let content = row.CopyText(span.start, span.finish)

                    content
                    + (if row.hardBreakAfter && row.sourceEnd < span.finish then
                           "\n"
                       else
                           ""))
                |> String.concat "")
        |> List.filter ((<>) "")
        |> String.concat "\n\n"

    member _.SelectedMarkdown =
        selectedSpans ()
        |> List.map (fun (entry, span) ->
            match span.displayCopy with
            | Some display -> display
            | None -> entry.text.Substring(span.start, span.finish - span.start))
        |> String.concat "\n\n"

    member _.Snapshot(?prepare: bool) =
        if defaultArg prepare true then
            relayout ()

        { entries = entries
          entryIndex = entryIndex
          entryOrder = entryOrder
          rowIndex = rowIndex
          cache = cache
          rows = rows
          simpleSymbols = simpleSymbols
          width = width
          height = height
          top = top
          follow = follow
          anchor = anchor
          selection = selection
          cursor = cursor
          keyboardSelecting = keyboardSelecting
          horizontal = horizontal
          layoutDirty = layoutDirty
          sourceChange = sourceChange }

/// Per-conversation reading state. Each operation returns a replacement value;
/// reading or drawing a snapshot never changes it.
type TranscriptState
    private
    (
        snapshot: TranscriptSnapshot,
        pendingEntries: Lazy<TranscriptEntry list> option,
        pendingSourceChange: (string -> TranscriptSourceChange) option
    ) =
    // Both projection and geometry are derived. Replacing a pending projection
    // keeps the last prepared snapshot, not a chain of unpresented revisions.
    let source =
        lazy
            (match pendingEntries with
             | None -> snapshot
             | Some entries ->
                 let working = TranscriptUpdate(snapshot)
                 working.SetEntries(entries.Value, reconcileSources = pendingSourceChange.IsNone)
                 working.SetSourceChange pendingSourceChange
                 working.Snapshot(prepare = false))

    let prepared = lazy (TranscriptUpdate(source.Value).Snapshot())

    new() = TranscriptState(TranscriptSnapshot.empty, None, None)

    member private _.Basis =
        if prepared.IsValueCreated then prepared.Value
        elif source.IsValueCreated then source.Value
        else snapshot

    member private _.Current =
        if prepared.IsValueCreated then
            prepared.Value
        else
            source.Value

    member private _.Read = TranscriptUpdate(prepared.Value)

    member private this.Change(action: TranscriptUpdate -> unit) =
        let working = TranscriptUpdate(this.Current)
        action working
        TranscriptState(working.Snapshot(prepare = false), None, None)

    member internal this.SetEntriesDeferred
        (
            entries: Lazy<TranscriptEntry list>,
            ?lookup: string -> TranscriptEntry option,
            ?summaryLookup: string -> TranscriptEntry option,
            ?validCursor: TranscriptPosition -> bool,
            ?sourceChange: string -> TranscriptSourceChange
        ) =
        let basis = this.Basis
        let lookupEntry = defaultArg lookup (fun _ -> None)
        let lookupSummary = defaultArg summaryLookup lookupEntry

        let pendingSourceChange =
            sourceChange
            |> Option.map (fun getChange ->
                let changes = Dictionary<string, TranscriptSourceChange>()

                fun id ->
                    match changes.TryGetValue id with
                    | true, change -> change
                    | _ ->
                        let change = getChange id
                        changes.Add(id, change)
                        change)

        match sourceChange with
        | Some _ when basis.selection.IsSome || basis.cursor.IsSome ->
            let transition = Option.get pendingSourceChange

            let cursorIsValid position =
                match validCursor, position with
                | Some isValid, _ -> isValid position
                | None, TranscriptPosition.Summary source ->
                    lookupSummary source.entryId
                    |> Option.exists (fun entry ->
                        let summary = TranscriptLayout.summarySource entry
                        summary <> "" && source.offset >= 0 && source.offset <= summary.Length)
                | None, TranscriptPosition.Text source ->
                    match transition source.entryId with
                    | TranscriptSourceChange.Unchanged ->
                        basis.entryIndex.TryFind source.entryId
                        |> Option.exists (fun entry -> source.offset >= 0 && source.offset <= entry.text.Length)
                    | TranscriptSourceChange.Append(previousLength, _) ->
                        source.offset >= 0 && source.offset <= previousLength
                    | TranscriptSourceChange.Unknown ->
                        lookupEntry source.entryId
                        |> Option.exists (fun entry -> source.offset >= 0 && source.offset <= entry.text.Length)

            let working = TranscriptUpdate(basis)
            working.ReconcileSourceChanges(transition, lookupEntry, lookupSummary)
            let validated = working.Snapshot(prepare = false)

            TranscriptState(
                { basis with
                    selection = validated.selection
                    cursor = basis.cursor |> Option.filter cursorIsValid },
                Some entries,
                pendingSourceChange
            )
        | _ when basis.selection.IsNone && validCursor.IsSome ->
            TranscriptState(
                { basis with
                    cursor = basis.cursor |> Option.filter validCursor.Value },
                Some entries,
                pendingSourceChange
            )
        | _ when basis.selection.IsSome || basis.cursor.IsSome ->
            match lookup with
            | Some lookup ->
                // Validate interaction sources immediately, without projecting unrelated history.
                let ids =
                    [ yield! basis.cursor |> Option.toList |> List.map _.EntryId
                      match basis.selection with
                      | Some selection ->
                          yield selection.anchor.EntryId
                          yield selection.active.EntryId
                          yield! selection.spans |> List.map _.entryId
                      | None -> () ]
                    |> List.distinct

                let working = TranscriptUpdate(basis)
                working.SetEntries(ids |> List.choose lookup)
                let validated = working.Snapshot(prepare = false)

                TranscriptState(
                    { basis with
                        selection = validated.selection
                        cursor = validated.cursor },
                    Some entries,
                    pendingSourceChange
                )
            | None -> this.SetEntries entries.Value
        | _ when basis.selection.IsSome || basis.cursor.IsSome -> this.SetEntries entries.Value
        | _ -> TranscriptState(basis, Some entries, pendingSourceChange)

    member this.Entry(id) = this.Current.entryIndex.TryFind id
    member this.Entries = this.Current.entries
    member this.Rows = this.Read.Rows |> Array.copy
    member this.VisibleRows = this.Read.VisibleRows
    member this.Top = this.Read.Top
    member this.Follow = this.Basis.follow
    member this.SimpleSymbols = this.Basis.simpleSymbols
    member this.HasNewContent = this.Read.HasNewContent
    member this.Selection = this.Read.Selection
    member this.SelectionRanges = this.Read.SelectionRanges
    member this.SelectionRegionRanges = this.Read.SelectionRegionRanges
    member this.Cursor = this.Read.Cursor
    member this.KeyboardSelecting = this.Read.KeyboardSelecting
    member this.HorizontalOffset = this.Read.HorizontalOffset
    member this.FocusedEntryId = this.Read.FocusedEntryId
    member this.AtStart = this.Read.AtStart
    member this.SelectedText = this.Read.SelectedText
    member this.SelectedMarkdown = this.Read.SelectedMarkdown

    /// Parse only when a code-copy action is requested. Cursor positions are
    /// source offsets, so display decoration and wrapping do not affect lookup.
    member this.CodeBlockAtCursor =
        let current = this.Current

        match current.cursor with
        | Some(TranscriptPosition.Text position) ->
            current.entries
            |> List.tryFind (fun entry -> entry.id = position.entryId && entry.kind <> Source)
            |> Option.bind (fun entry ->
                let parsed = Markdown.Parse(entry.text, TranscriptMarkdown.pipeline)

                let rec find (block: Block) =
                    match block with
                    | :? CodeBlock as code ->
                        let containsCursor =
                            code.Lines.Lines
                            |> Seq.take code.Lines.Count
                            |> Seq.exists (fun line ->
                                position.offset >= line.Position && position.offset <= line.Slice.End + 1)

                        if containsCursor then Some(code.Lines.ToString()) else None
                    | :? ContainerBlock as container -> container |> Seq.tryPick find
                    | _ -> None

                parsed |> Seq.tryPick find)
        | _ -> None

    member this.Bookmark() = this.Read.Bookmark()
    member this.LinkAt(column, line) = this.Read.LinkAt(column, line)
    member this.HitTest(column, line) = this.Read.HitTest(column, line)
    member this.HitTestAfter(column, line) = this.Read.HitTestAfter(column, line)
    member this.HitDisclosure(column, line) = this.Read.HitDisclosure(column, line)

    member this.RestoreBookmark(saved) =
        this.Change(fun working -> working.RestoreBookmark(saved))

    member this.SetEntries(entries) =
        if entries = this.Current.entries then
            this
        else
            this.Change(fun working -> working.SetEntries(entries))

    member this.SetSimpleSymbols(enabled) =
        if this.Basis.simpleSymbols = enabled then
            this
        else
            this.Change(fun working -> working.SetSimpleSymbols(enabled))

    member this.Layout(columns, lines) =
        let current = this.Current

        if
            not current.layoutDirty
            && current.width = max 1 columns
            && current.height = max 1 lines
        then
            this
        else
            this.Change(fun working -> working.Layout(columns, lines))

    member this.Scroll(delta) =
        this.Change(fun working -> working.Scroll(delta))

    member this.JumpToLatest() =
        this.Change(fun working -> working.JumpToLatest())

    member this.Reveal(entryId) =
        this.Change(fun working -> working.Reveal(entryId) |> ignore)

    member this.ScrollHorizontal(delta) =
        this.Change(fun working -> working.ScrollHorizontal(delta))

    member this.BeginSelection(position: TextPosition) =
        this.Change(fun working -> working.BeginSelection(position))

    member this.ExtendSelection(position: TextPosition) =
        this.Change(fun working -> working.ExtendSelection(position))

    member this.BeginSelectionAt(position: TranscriptPosition) =
        this.Change(fun working -> working.BeginSelectionAt(position))

    member this.ExtendSelectionAt(position: TranscriptPosition) =
        this.Change(fun working -> working.ExtendSelectionAt(position))

    member this.ClearSelection() =
        this.Change(fun working -> working.ClearSelection())

    /// Confirmation may release only the selection that initiated the copy.
    member this.ClearCopiedSelection(original: TranscriptState) =
        match this.Current.selection, original.Current.selection with
        | Some current, Some copied when obj.ReferenceEquals(current, copied) -> this.ClearSelection()
        | _ -> this

    member this.SetCursor(position) =
        this.Change(fun working -> working.SetCursor(position))

    member this.ToggleKeyboardSelection() =
        this.Change(fun working -> working.ToggleKeyboardSelection())

    member this.SelectWord(position: TextPosition) =
        this.Change(fun working -> working.SelectWord(TranscriptPosition.Text position))

    member this.SelectWordAt(position: TranscriptPosition) =
        this.Change(fun working -> working.SelectWord(position))

    member this.MoveToStart() =
        this.Change(fun working -> working.MoveToStart())

    member this.MoveToEnd() =
        this.Change(fun working -> working.MoveToEnd())

    member this.MoveHorizontal(delta, extend) =
        this.Change(fun working -> working.MoveHorizontal(delta, extend))

    member this.MoveCursor(delta, extend) =
        this.Change(fun working -> working.MoveCursor(delta, extend))
