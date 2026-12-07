namespace Galatea.Terminal

open System
open System.Collections.Generic
open System.Collections.Immutable

/// A rectangle of cells.
[<Struct>]
type Rect =
    {
        X: int
        Y: int
        Width: int
        Height: int
    }

    member this.Right = this.X + this.Width
    member this.Bottom = this.Y + this.Height

    member this.Contains(column, row) =
        column >= this.X && column < this.Right && row >= this.Y && row < this.Bottom

    member this.Intersect(other: Rect) =
        let x = max this.X other.X
        let y = max this.Y other.Y

        {
            X = x
            Y = y
            Width = max 0 (min this.Right other.Right - x)
            Height = max 0 (min this.Bottom other.Bottom - y)
        }

    static member Empty = { X = 0; Y = 0; Width = 0; Height = 0 }

/// How much of a stack's axis an element takes.
[<RequireQualifiedAccess>]
type Size =
    /// Exactly this many cells.
    | Fixed of int
    /// A share of the space left after fixed and content sizes, by weight.
    | Fill of int
    /// What the element needs for its content.
    | Content

/// The styles controls draw with. `Selected` also marks focus.
type Theme =
    {
        CursorColor: Color
        SectionHeader: Style
        ListInactiveSelected: Style
        Text: Style
        Muted: Style
        Accent: Style
        SecondaryAccent: Style
        Attention: Style
        Error: Style
        Selected: Style
        ListSelected: Style
        Hover: Style
        Border: Style
        FocusedBorder: Style
        Surface: Color
        Scrim: Color
        Placeholder: Style
    }

    static member Plain =
        {
            CursorColor = Default
            SectionHeader =
                Style.Default
                |> Style.withAttributes (TextAttributes.Bold ||| TextAttributes.Dim)
            ListInactiveSelected = Style.Default |> Style.withAttributes TextAttributes.Bold
            Text = Style.Default
            Muted = Style.Default |> Style.withAttributes TextAttributes.Dim
            Accent = Style.Default |> Style.withAttributes TextAttributes.Bold
            SecondaryAccent = Style.Default |> Style.withAttributes TextAttributes.Bold
            Attention = Style.Default |> Style.withAttributes TextAttributes.Bold
            Error = Style.Default |> Style.withAttributes TextAttributes.Bold
            Selected = Style.Default |> Style.withAttributes TextAttributes.Reverse
            ListSelected =
                Style.Default
                |> Style.withAttributes (TextAttributes.Bold ||| TextAttributes.Reverse)
            Hover = Style.Default |> Style.withAttributes TextAttributes.Underline
            Border = Style.Default |> Style.withAttributes TextAttributes.Dim
            FocusedBorder = Style.Default |> Style.withAttributes TextAttributes.Bold
            Surface = Default
            Scrim = Default
            Placeholder = Style.Default |> Style.withAttributes TextAttributes.Dim
        }

/// A pointer event as an element receives it: absolute and element-relative positions.
type MouseArgs =
    {
        Column: int
        Row: int
        LocalColumn: int
        LocalRow: int
        Bounds: Rect
        Button: MouseButton
        Modifiers: Modifiers
        ClickCount: int
    }

/// A drag in progress. The element that began it receives every later
/// movement and the release, even outside its bounds.
[<NoEquality; NoComparison>]
type DragSession =
    {
        Move: MouseArgs -> unit
        Finish: MouseArgs -> unit
        Wheel: (int -> MouseArgs -> unit) option
    }

/// Focus operations available to input handlers.
type IFocusControl =
    abstract FocusNext: unit -> unit
    abstract FocusPrevious: unit -> unit
    abstract FocusVertical: delta: int -> unit
    abstract FocusHorizontal: delta: int -> unit
    abstract Focus: key: string -> unit

/// Identifies a built-in role on a key binding so customizers can rebind or remove it without hardcoding key chords.
[<RequireQualifiedAccess; Struct>]
type BindingRole =
    | None
    | Activate
    | Newline
    | StandaloneText

[<RequireQualifiedAccess>]
type PointerHit =
    | Content of key: string * source: string * offset: int
    | Header of key: string * source: string * offset: int
    | Action of key: string * source: string * offset: int
    | Empty

/// Input handling for one element. Controls install their defaults first; the
/// element's configurators then add, replace, or remove bindings.
type Bindings(focus: IFocusControl, ?bounds: Rect) =
    let keys = List<struct (KeyPress * BindingRole * (unit -> unit))>()
    let mutable text: (string -> bool) option = None
    let mutable textBatch: (string -> unit) option = None

    member _.Focus = focus
    member _.Bounds = defaultArg bounds Rect.Empty
    member val internal SelectedListIndex: unit -> int option = (fun () -> None) with get, set

    member val internal OnEditorPointerSelection: (string -> unit) option = None with get, set

    member val internal ListClick: (int -> MouseArgs -> bool) option = None with get, set

    /// Bind a key, replacing any earlier binding of the same key.
    member this.Bind(press: KeyPress, action: unit -> unit, ?role: BindingRole) =
        this.Remove press
        keys.Add(struct (press, defaultArg role BindingRole.None, action))

    /// Bind a chord in preference form, such as "Ctrl+C". Unknown chords are ignored.
    member this.Bind(chord: string, action: unit -> unit, ?role: BindingRole) =
        KeyChord.tryParse chord
        |> Option.iter (fun press -> this.Bind(press, action, defaultArg role BindingRole.None))

    member _.Remove(press: KeyPress) =
        keys.RemoveAll(fun struct (candidate, _, _) -> candidate = press) |> ignore

    member this.Remove(chord: string) =
        KeyChord.tryParse chord |> Option.iter this.Remove

    /// Remove every key bound to a role, such as a control's Activation role.
    member _.RemoveRole(role: BindingRole) =
        keys.RemoveAll(fun struct (_, candidate, _) -> candidate = role) |> ignore

    /// The action registered for a role, if any key is bound to it.
    member _.RoleAction(role: BindingRole) =
        keys
        |> Seq.tryFind (fun struct (_, candidate, _) -> candidate = role)
        |> Option.map (fun struct (_, _, action) -> action)

    member _.TryFind(press: KeyPress, ?withinTextRun: bool) =
        keys
        |> Seq.tryFind (fun struct (candidate, role, _) ->
            candidate = press
            && (role <> BindingRole.StandaloneText || not (defaultArg withinTextRun false)))
        |> Option.map (fun struct (_, _, action) -> action)

    member _.Keys = keys |> Seq.map (fun struct (press, _, _) -> press) |> List.ofSeq

    /// Typed text; return true when handled. Only focused elements receive text.
    member _.Text
        with get () = text
        and set value =
            text <- value
            // Replacing single-character handling requires an explicit new
            // decision about whether adjacent characters can share a commit.
            textBatch <- None

    /// Opt in when inserting a run has the same observable effect as inserting
    /// its grapheme clusters in order. Key bindings still split the run.
    member _.TextBatch
        with get () = textBatch
        and set value = textBatch <- value

    /// Characters that can change the target or meaning of following input.
    member val TextBatchBoundary: (string -> bool) option = None with get, set

    member val Paste: (string -> bool) option = None with get, set
    member val internal AcceptClick: MouseArgs -> bool = (fun _ -> true) with get, set
    member val Click: (MouseArgs -> unit) option = None with get, set
    member val HoverEnter: (unit -> unit) option = None with get, set
    member val DoubleClick: (MouseArgs -> unit) option = None with get, set
    member val RightClick: (MouseArgs -> unit) option = None with get, set

    /// Wheel movement: negative up, positive down, in rows.
    member val Wheel: (int -> MouseArgs -> unit) option = None with get, set

    /// Start a left-button drag; None declines it.
    member val Drag: (MouseArgs -> DragSession option) option = None with get, set

    /// Opt into right-button capture. None preserves immediate RightClick behavior.
    member val RightDrag: (MouseArgs -> DragSession option) option = None with get, set

/// A run of text in one style.
type Span =
    {
        Text: string
        Style: Style
        NoSelect: bool
    }

type TextMode =
    /// Lines longer than the width are cut.
    | Clip
    /// Lines longer than the width end with an ellipsis.
    | Ellipsis
    /// Lines wrap at spaces, or at character boundaries within long words.
    | Wrap

type Axis =
    | Horizontal
    | Vertical

/// Draws into a buffer relative to an element's bounds, clipped to what is visible.
type Painter(buffer: CellBuffer, bounds: Rect, clip: Rect, ?hover: struct (int * int)) =
    let visible = bounds.Intersect clip

    member _.Width = bounds.Width
    member _.Height = bounds.Height
    member _.Bounds = bounds
    member _.Buffer = buffer

    member internal _.Hover =
        hover
        |> Option.filter (fun struct (x, y) -> visible.Contains(x, y))
        |> Option.map (fun struct (x, y) -> struct (x - bounds.X, y - bounds.Y))

    /// Write text at an element-relative position. Returns the relative column
    /// after the text, counting clipped columns.
    member _.Write(column: int, row: int, text: string, style: Style, ?noSelect, ?ranges) =
        let y = bounds.Y + row
        let x = bounds.X + column

        if y >= visible.Y && y < visible.Bottom && x < visible.Right then
            buffer.Write(x, y, text, style, visible.Right, visible.X, ?noSelect = noSelect, ?ranges = ranges)
            - bounds.X
        else
            column + TextWidth.measure text

    member internal _.Write(column: int, row: int, text: string, start: int, finish: int, style: Style) =
        let y = bounds.Y + row
        let x = bounds.X + column

        if y >= visible.Y && y < visible.Bottom && x < visible.Right then
            buffer.WriteRange(x, y, text, start, finish, style, visible.Right, visible.X, false, [])
            - bounds.X
        else
            column + TextWidth.measureSpan (text.AsSpan(start, finish - start))

    member internal _.MarkSoftWrap(column, row, spaces, ?indent) =
        let x, y = bounds.X + column, bounds.Y + row

        if visible.Contains(x, y) && y + 1 < visible.Bottom then
            buffer.MarkSoftWrap(x, y, max visible.X (bounds.X + defaultArg indent 0), spaces)

    member internal _.MarkBlankLine(row) =
        let y = bounds.Y + row

        if visible.Contains(visible.X, y) then
            buffer.MarkBlankLine(visible.X, y)

    member internal _.MarkNoSelect() =
        buffer.MarkNoSelect(visible.X, visible.Y, visible.Width, visible.Height)

    member _.Fill(column: int, row: int, columns: int, rows: int, style: Style) =
        let requested =
            {
                X = bounds.X + column
                Y = bounds.Y + row
                Width = columns
                Height = rows
            }

        let area = requested.Intersect visible

        if area.Width > 0 && area.Height > 0 then
            buffer.Fill(area.X, area.Y, area.Width, area.Height, style)

    member internal _.FillEditor(style: Style) =
        buffer.FillEditor(visible.X, visible.Y, visible.Width, visible.Height, style)

    member this.FillAll(style: Style) =
        this.Fill(0, 0, bounds.Width, bounds.Height, style)

    /// Put one prepared cell at a relative position, if visible.
    member _.Set(column: int, row: int, cell: Cell) =
        let x, y = bounds.X + column, bounds.Y + row

        if visible.Contains(x, y) && (cell.Width < 2 || x + 1 < visible.Right) then
            buffer.Write(x, y, cell.Text, cell.Style, visible.Right, visible.X, noSelect = cell.NoSelect)
            |> ignore

    member internal _.PlaceCell(column, row, cell: Cell) =
        let x, y = bounds.X + column, bounds.Y + row

        if
            cell.Width > 0
            && visible.X < visible.Right
            && y >= visible.Y
            && y < visible.Bottom
        then
            if x >= visible.X && x + cell.Width <= visible.Right then
                buffer.PlaceCell(x, y, cell)
            elif x < visible.Right && x + cell.Width > visible.X then
                buffer.PlaceCell(max x visible.X, y, Cell.space cell.Style)

    /// Draw a validated glyph; replace a clipped wide half with a space.
    member _.WriteGlyph(column: int, row: int, glyph: PreparedGlyph, style: Style) =
        let x, y = bounds.X + column, bounds.Y + row

        if y >= visible.Y && y < visible.Bottom then
            if x >= visible.X && x + glyph.Width <= visible.Right then
                buffer.WriteGlyph(x, y, glyph, style)
            elif x < visible.Right && x + glyph.Width > visible.X then
                buffer.Fill(max x visible.X, y, min (x + glyph.Width) visible.Right - max x visible.X, 1, style)

    /// Attach a pixel graphics placement when the target cell rectangle is completely unclipped.
    member internal _.PlaceGraphics
        (id: int, column: int, row: int, columns: int, rows: int, payload: GraphicsPayload, ?format: GraphicsFormat)
        =
        let target =
            {
                X = bounds.X + column
                Y = bounds.Y + row
                Width = columns
                Height = rows
            }

        if
            columns > 0
            && rows > 0
            && id > 0
            && not payload.IsEmpty
            && target.Intersect visible = target
        then
            buffer.Raster <-
                ValueSome
                    {
                        Id = id
                        Format = defaultArg format GraphicsFormat.KittyPng
                        Column = target.X
                        Row = target.Y
                        Columns = columns
                        Rows = rows
                        Payload = payload
                    }

    member this.PlaceGraphics
        (id: int, column: int, row: int, columns: int, rows: int, payload: string, ?format: GraphicsFormat)
        =
        if not (String.IsNullOrEmpty payload) then
            this.PlaceGraphics(id, column, row, columns, rows, GraphicsPayload.FromText payload, ?format = format)

    /// A painter for a region inside this one, in this painter's coordinates.
    member _.Region(column: int, row: int, columns: int, rows: int) =
        Painter(
            buffer,
            {
                X = bounds.X + column
                Y = bounds.Y + row
                Width = max 0 columns
                Height = max 0 rows
            },
            visible
        )

[<NoEquality; NoComparison>]
type ButtonSpec =
    {
        Label: string
        Framed: bool
        Focusable: bool
        Style: Style option
        Activate: unit -> unit
    }

[<RequireQualifiedAccess>]
type ListValueTone =
    | Accent
    | SecondaryAccent
    | Muted
    | Attention
    | Styled of Style

[<RequireQualifiedAccess>]
type ListRangeStyle =
    | Styled of Style
    | BackdropForeground of Color

/// A list with one highlighted item. `Selected` is the owner's current choice;
/// the list follows it whenever it changes, and reports keyboard or pointer
/// movement through `OnFocus`.
[<NoEquality; NoComparison>]
type ListSpec =
    {
        Items: ImmutableArray<string>
        /// Rows used as section headings are skipped by selection and activation.
        SectionHeaders: Set<int>
        Dividers: Set<int>
        ActivateOnClick: bool
        /// Optional `(valueStartIndex, tone)` per item for coloring a suffix, or the whole label at index zero.
        ValueColumns: ImmutableArray<(int * ListValueTone) option>
        /// Sorted, non-overlapping style runs in UTF-16 offsets of each item label.
        StyledRanges: Map<int, (int * int * ListRangeStyle) list>
        /// Draw the active selection marker even while focus is elsewhere.
        ActiveWhenUnfocused: bool
        /// Optional owner identity for retained view state, independent of the focus key.
        ViewKey: string option
        /// A list with no matching selection uses -1 until the user selects a row.
        Selected: int
        OnFocus: int -> unit
        OnActivate: int -> unit
    }

    member this.StateKey(key) = this.ViewKey |> Option.defaultValue key

    member internal this.TryItem index =
        if index >= 0 && index < this.Items.Length then
            Some this.Items[index]
        else
            None

    member this.IsSelectable index =
        index >= 0
        && index < this.Items.Length
        && not (this.SectionHeaders.Contains index)
        && not (this.Dividers.Contains index)


[<NoEquality; NoComparison>]
type EditSpec =
    {
        Editor: TextEditor
        /// Publish the replacement editor through the owner's update.
        OnChange: TextEditor -> unit
        /// Drawn before the first row, such as "> ".
        Prompt: string
        PromptStyle: Style
        /// Shown in the placeholder style while the text is empty; never text.
        Placeholder: string
        ShowPlaceholderWhenFocused: bool
        /// Soft-wrap long lines; otherwise scroll horizontally on one row.
        Wrap: bool
        /// Accept line breaks from Enter and paste.
        Multiline: bool
        /// The least rows reserved by the editor. Use 1 for ordinary input.
        MinimumRows: int
        /// The most rows the editor grows to before it scrolls.
        MaximumRows: int
    }

[<NoEquality; NoComparison>]
type CanvasSpec =
    {
        Draw: Painter -> unit
        /// Height needed for a width, for content sizing.
        Measure: int -> int
        Focusable: bool
    }

type BorderSpec =
    {
        Style: Style
        /// Used instead of `Style` while focus is inside the border.
        FocusedStyle: Style option
        Title: string
    }

[<NoEquality; NoComparison>]
type Element =
    {
        Node: Node
        /// Stable identity for focus and view state, such as a list's scroll
        /// position. Focusable elements need a key unique within the frame.
        Key: string
        /// A named area for focus navigation, such as "composer".
        Region: string
        FocusScope: bool
        Focusable: bool
        PointerTransparent: bool
        NoSelect: bool
        PointerRowKeys: string option list
        PointerHit: (Rect -> int -> int -> PointerHit) option
        HoverHit: (Rect -> int -> int -> struct (string * int) voption) option
        /// Exclude from `FocusVertical` unless no other target exists in that direction.
        SkipVerticalNavigation: bool
        Width: Size
        Height: Size
        Configure: (Bindings -> unit) list
    }

and [<NoEquality; NoComparison>] Layer =
    {
        Content: Element
        Kind: LayerKind
    }

    member this.Modal =
        match this.Kind with
        | LayerKind.Modal _ -> true
        | _ -> false

    member this.OnOutsideClick =
        match this.Kind with
        | LayerKind.Modal action -> action
        | _ -> None

and [<RequireQualifiedAccess; NoEquality; NoComparison>] LayerKind =
    | Backdrop
    | Overlay
    | Modal of onOutsideClick: (unit -> unit) option

and [<NoEquality; NoComparison>] Node =
    | Empty
    | Label of Span list list * TextMode
    | Stack of Axis * Element list
    /// Children placed left to right, wrapping to further rows.
    | Flow of Element list
    | Layers of Layer list
    | Padded of left: int * right: int * top: int * bottom: int * Element
    | Bordered of BorderSpec * Element
    /// Fill the area with a style, which text inside inherits.
    | Painted of Style * Element
    | FrostedScrim of tint: Color * amount: float * Element
    | Canvas of CanvasSpec
    | Button of ButtonSpec
    | ListBox of ListSpec
    | Edit of spec: EditSpec * masked: bool
    /// Vertical scrolling for content taller than the area.
    | Scroll of Element
    /// Place the child at an offset within a layer, at its own size.
    | Placed of column: int * row: int * Element

/// Builders for elements. Sizes default to the full width and content height.
module Ui =
    let element node =
        {
            Node = node
            Key = ""
            Region = ""
            FocusScope = false
            Focusable = false
            PointerTransparent = false
            NoSelect = false
            PointerRowKeys = []
            PointerHit = None
            HoverHit = None
            SkipVerticalNavigation = false
            Width = Size.Fill 1
            Height = Size.Content
            Configure = []
        }

    let empty = element Empty

    let span text style =
        {
            Text = text
            Style = style
            NoSelect = false
        }

    let decoration text style =
        {
            Text = text
            Style = style
            NoSelect = true
        }

    let noSelect (element: Element) = { element with NoSelect = true }

    let internal pointerHit hit element = { element with PointerHit = Some hit }
    let internal hoverHit hit element = { element with HoverHit = Some hit }

    let internal pointerRows keys element = { element with PointerRowKeys = keys }

    /// Text in lines of styled spans. Unstyled spans inherit the theme text.
    let spans mode (lines: Span list list) = element (Label(lines, mode))

    let text (value: string) =
        spans
            Clip
            (value.Split('\n')
             |> Array.map (fun line -> [ span line Style.Default ])
             |> List.ofArray)

    let styled style (value: string) =
        spans Clip (value.Split('\n') |> Array.map (fun line -> [ span line style ]) |> List.ofArray)

    let wrapped (value: string) =
        spans
            Wrap
            (value.Split('\n')
             |> Array.map (fun line -> [ span line Style.Default ])
             |> List.ofArray)

    let vertical children = element (Stack(Vertical, children))

    let horizontal children =
        { element (Stack(Horizontal, children)) with
            Height = Size.Content
        }

    let flow children = element (Flow children)

    let layers (children: Layer list) =
        { element (Layers children) with
            Height = Size.Fill 1
        }

    let layer content =
        {
            Content = content
            Kind = LayerKind.Overlay
        }

    let backdrop content =
        {
            Content = content
            Kind = LayerKind.Backdrop
        }

    let scrimModal onOutside content =
        {
            Content = content
            Kind = LayerKind.Modal onOutside
        }

    let pad left right top bottom child =
        { element (Padded(left, right, top, bottom, child)) with
            Width = child.Width
            Height = child.Height
        }

    let border spec child =
        { element (Bordered(spec, child)) with
            Width = child.Width
            Height = child.Height
        }

    let paint style child =
        { element (Painted(style, child)) with
            Width = child.Width
            Height = child.Height
        }

    let frostedScrim tint amount child =
        { element (FrostedScrim(tint, amount, child)) with
            Width = child.Width
            Height = child.Height
        }

    let canvas spec = element (Canvas spec)

    let private buttonElement framed focusable style label activate =
        { element (
              Button
                  {
                      Label = label
                      Framed = framed
                      Focusable = focusable
                      Style = style
                      Activate = activate
                  }
          ) with
            Width = Size.Content
        }

    let button label activate =
        buttonElement true true None label activate

    let styledButton style label activate =
        buttonElement true true (Some style) label activate

    let internal inlineButton style label activate =
        buttonElement false true (Some style) label activate

    let internal inlineClickButton style label activate =
        buttonElement false false (Some style) label activate

    let listBox spec = element (ListBox spec)
    let editor spec = element (Edit(spec, false))

    let maskedEditor spec =
        element (
            Edit(
                { spec with
                    Editor = spec.Editor.WithoutUndo()
                },
                true
            )
        )

    let pointerTransparent (element: Element) =
        { element with
            PointerTransparent = true
        }

    let focusable (element: Element) = { element with Focusable = true }

    let scroll child =
        { element (Scroll child) with
            Height = Size.Fill 1
        }

    let placed column row child =
        { element (Placed(column, row, child)) with
            Height = Size.Fill 1
        }

    let key value (element: Element) = { element with Key = value }
    let region value (element: Element) = { element with Region = value }

    /// Confine focus traversal and pointer input to this subtree.
    let focusScope (element: Element) = { element with FocusScope = true }

    let skipVertical (element: Element) =
        { element with
            SkipVerticalNavigation = true
        }

    let width size (element: Element) = { element with Width = size }
    let height size (element: Element) = { element with Height = size }

    let fixedWidth cells (element: Element) =
        { element with
            Width = Size.Fixed cells
        }

    let fixedHeight cells (element: Element) =
        { element with
            Height = Size.Fixed cells
        }

    let fillWidth (element: Element) = { element with Width = Size.Fill 1 }
    let fillHeight (element: Element) = { element with Height = Size.Fill 1 }

    let fill (element: Element) =
        { element with
            Width = Size.Fill 1
            Height = Size.Fill 1
        }

    /// Add input handling, applied after the control's own defaults.
    let bind configure (element: Element) =
        { element with
            Configure = element.Configure @ [ configure ]
        }
