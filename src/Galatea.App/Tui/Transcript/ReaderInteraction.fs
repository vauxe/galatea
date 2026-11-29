namespace Galatea.Tui

[<RequireQualifiedAccess>]
type ReaderAction =
    | Scroll of int
    | Page of int
    | MoveCursor of delta: int * selecting: bool
    | MoveHorizontal of delta: int * selecting: bool
    | JumpToLatest
    | MoveToStart
    | MoveToEnd
    | ToggleSelection
    | ClearSelection
    | ExpandFocused
    | Click of ReaderPointer
    | SelectWord of ReaderPointer
    | BeginDrag of ReaderPointer
    | Drag of origin: ReaderPointer * current: ReaderPointer
    | FinishDrag of origin: ReaderPointer * current: ReaderPointer

and ReaderPointer =
    { displayed: TranscriptState
      column: int
      row: int
      width: int
      height: int
      screenPoint: struct (int * int) }

[<RequireQualifiedAccess>]
type ReaderSignal =
    | Copy of string
    | Expand of string
    | LoadEarlier
    | OpenLink of string
    | BlankClick

module ReaderInteraction =
    let copyCodeLabel = "[Copy]"

    let private sameSource (shown: TranscriptState) (live: TranscriptState) (position: TranscriptPosition) =
        match shown.Entry position.EntryId, live.Entry position.EntryId with
        | Some original, Some latest ->
            original.kind = latest.kind
            && (match position with
                | TranscriptPosition.Text _ -> original.text = latest.text
                | TranscriptPosition.Summary _ -> original.label = latest.label && original.state = latest.state)
        | _ -> false

    let private anchorPreserved (shown: TranscriptState) (live: TranscriptState) (position: TranscriptPosition) =
        match position, shown.Entry position.EntryId, live.Entry position.EntryId with
        | TranscriptPosition.Text _, Some original, Some latest ->
            original.kind = latest.kind
            && latest.text.StartsWith(original.text, System.StringComparison.Ordinal)
        | _ -> sameSource shown live position

    let private sourceStillAt pointer (live: TranscriptState) (position: TranscriptPosition) =
        sameSource pointer.displayed live position
        && live.HitTest(pointer.column, pointer.row) = Some position

    let private codeHit pointer (reader: TranscriptState) =
        if
            pointer.width >= 12
            && pointer.column >= pointer.width - copyCodeLabel.Length
            && pointer.row >= 0
        then
            reader.CodeHeaderSource pointer.row
        else
            None

    let private expand id (reader: TranscriptState) =
        reader.Entry id
        |> Option.filter (fun entry ->
            match entry.kind with
            | Tool
            | Reasoning
            | Shell
            | Compacted -> true
            | _ -> false)
        |> Option.map (fun _ -> ReaderSignal.Expand id)
        |> Option.toList

    let private finish (reader: TranscriptState) =
        match reader.SelectedText with
        | "" -> reader.ClearSelection(), []
        | text -> reader, [ ReaderSignal.Copy text ]

    let private drag origin pointer (reader: TranscriptState) =
        match origin.displayed.HitTest(origin.column, origin.row) with
        | Some position when
            anchorPreserved origin.displayed reader position
            && (reader.Selection |> Option.map fst) = Some position
            ->
            let vertical =
                if pointer.row < 0 then -1
                elif pointer.row >= reader.VisibleRows.Length then 1
                else 0

            let next = if vertical = 0 then reader else reader.Scroll vertical

            let horizontal =
                if pointer.column < 0 then -1
                elif pointer.column >= pointer.width then 1
                else 0

            let next =
                if horizontal = 0 then
                    next
                else
                    next.ScrollHorizontal horizontal

            let line = max 0 (min (next.VisibleRows.Length - 1) pointer.row)

            let hit =
                next.HitTest(pointer.column, line)
                |> Option.bind (fun endpoint ->
                    let forward =
                        if endpoint.EntryId = position.EntryId then
                            let key =
                                function
                                | TranscriptPosition.Summary pos -> 0, pos.offset
                                | TranscriptPosition.Text pos -> 1, pos.offset

                            key endpoint > key position
                            || (key endpoint = key position && pointer.column > origin.column)
                        else
                            let index id =
                                next.Entries |> List.tryFindIndex (fun entry -> entry.id = id)

                            match index position.EntryId, index endpoint.EntryId with
                            | Some first, Some last -> last > first
                            | _ -> false

                    if forward then
                        next.HitTestAfter(pointer.column, line)
                    else
                        Some endpoint)

            let next = hit |> Option.map next.ExtendSelectionAt |> Option.defaultValue next

            let next =
                if next.Selection.IsNone then
                    next.WithDragPoint None
                else
                    next

            next,
            [ if vertical < 0 && next.AtStart then
                  ReaderSignal.LoadEarlier ]
        | _ -> (reader.ClearSelection()).WithDragPoint None, []

    let update action (reader: TranscriptState) =
        let scroll amount =
            let next = reader.Scroll amount

            next,
            [ if amount < 0 && next.AtStart then
                  ReaderSignal.LoadEarlier ]

        let pointer action pointer =
            action pointer (reader.Layout(pointer.width, pointer.height))

        match action with
        | ReaderAction.Scroll amount -> scroll amount
        | ReaderAction.Page direction -> scroll (direction * max 1 reader.VisibleRows.Length)
        | ReaderAction.MoveCursor(delta, selecting) -> reader.MoveCursor(delta, selecting), []
        | ReaderAction.MoveHorizontal(delta, selecting) -> reader.MoveHorizontal(delta, selecting), []
        | ReaderAction.JumpToLatest -> reader.JumpToLatest(), []
        | ReaderAction.MoveToStart -> reader.MoveToStart(), [ ReaderSignal.LoadEarlier ]
        | ReaderAction.MoveToEnd -> reader.MoveToEnd(), []
        | ReaderAction.ToggleSelection -> reader.ToggleKeyboardSelection(), []
        | ReaderAction.ClearSelection -> reader.ClearSelection(), []
        | ReaderAction.ExpandFocused ->
            reader,
            (reader.FocusedEntryId
             |> Option.map (fun id -> expand id reader)
             |> Option.defaultValue [])
        | ReaderAction.Click point ->
            pointer
                (fun point live ->
                    let shown = point.displayed

                    match codeHit point shown with
                    | Some source when
                        codeHit point live = Some source
                        && shown.Entry source.entryId = live.Entry source.entryId
                        ->
                        live,
                        (shown.CopyCodeAtHeader point.row
                         |> Option.map ReaderSignal.Copy
                         |> Option.toList)
                    | Some _ -> live, []
                    | None ->
                        match shown.HitDisclosure(point.column, point.row) with
                        | Some id when live.HitDisclosure(point.column, point.row) = Some id -> live, expand id live
                        | Some _ -> live, []
                        | None ->
                            match shown.HitTest(point.column, point.row) with
                            | None when live.HitTest(point.column, point.row).IsNone ->
                                live, [ ReaderSignal.BlankClick ]
                            | Some position when sourceStillAt point live position ->
                                live.SetCursor position,
                                (shown.LinkAt(point.column, point.row)
                                 |> Option.map ReaderSignal.OpenLink
                                 |> Option.toList)
                            | _ -> live, [])
                point
        | ReaderAction.SelectWord point ->
            pointer
                (fun point live ->
                    match point.displayed.HitTest(point.column, point.row) with
                    | None when
                        live.HitTest(point.column, point.row).IsNone
                        && point.displayed.HitDisclosure(point.column, point.row).IsNone
                        ->
                        live, [ ReaderSignal.BlankClick ]
                    | Some position when sourceStillAt point live position -> live.SelectWordAt position |> finish
                    | _ -> live, [])
                point
        | ReaderAction.BeginDrag point ->
            pointer
                (fun point live ->
                    match point.displayed.HitTest(point.column, point.row) with
                    | Some position when
                        anchorPreserved point.displayed live position
                        && live.HitTest(point.column, point.row) = Some position
                        ->
                        (live.BeginSelectionAt position).WithDragPoint(Some point.screenPoint), []
                    | _ -> live.WithDragPoint None, [])
                point
        | ReaderAction.Drag(origin, point) ->
            pointer
                (fun point live ->
                    if live.DragPoint.IsNone then
                        live, []
                    else
                        let next, signals = drag origin point live
                        let dragPoint = next.Selection |> Option.map (fun _ -> point.screenPoint)
                        next.WithDragPoint dragPoint, signals)
                point
        | ReaderAction.FinishDrag(origin, point) ->
            pointer
                (fun point live ->
                    if live.DragPoint.IsNone then
                        live, []
                    else
                        let next, signals =
                            if live.DragPoint = Some point.screenPoint then
                                match origin.displayed.HitTest(origin.column, origin.row) with
                                | Some position when
                                    anchorPreserved origin.displayed live position
                                    && (live.Selection |> Option.map fst) = Some position
                                    ->
                                    live, []
                                | _ -> live.ClearSelection(), []
                            else
                                drag origin point live

                        let next, copied = finish next
                        next.WithDragPoint None, signals @ copied)
                point
