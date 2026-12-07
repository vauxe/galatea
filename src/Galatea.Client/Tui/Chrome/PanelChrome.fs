namespace Galatea.Tui

open Galatea.Terminal

module internal PanelChrome =
    let bodyWidth width = max 1 (width - 4)

    let statusStrip (scope: PanelKeyScope) width height spans =
        [
            if not (List.isEmpty spans) then
                let strip = Ui.spans Wrap [ spans ] |> Ui.pad 2 2 0 0
                let maxRows = max 1 (height / 4)

                if UiMeasure.height strip width <= maxRows then
                    strip
                else
                    strip
                    |> Ui.scroll
                    |> Ui.key (scope.key "heading-status")
                    |> Ui.focusable
                    |> Ui.fixedHeight maxRows
        ]

    let render
        (scope: PanelKeyScope)
        palette
        width
        height
        (terminal: UiInteractionState)
        dismissLabel
        dismiss
        copyText
        copyReader
        retry
        status
        footerStatus
        (presentation: PanelPresentation)
        =
        let rule = PanelWidgets.rule palette

        let hintButton key =
            ClientChrome.hintControl palette (scope.key key)

        let bodyWidth = bodyWidth width

        let heading =
            match presentation.header with
            | PanelHeader.Title(title, summary) -> rule width ("◇ " + title) summary
            | PanelHeader.FilterBar filter -> Ui.horizontal [ filter |> Ui.fillWidth ]

        let heading = heading |> Ui.key (scope.key "heading")

        let heading = Ui.vertical (heading :: status)

        let view = terminal.View
        let focused = terminal.FocusedKey

        let measuredBounds =
            { Rect.Empty with
                Width = bodyWidth
                Height = max 1 (height - 2)
            }

        let metadata =
            UiLayout.arrange
                view
                focused
                (Ui.vertical (heading :: (presentation.body @ presentation.pinnedActions)))
                measuredBounds
                measuredBounds
            |> UiLayout.controlMetadata view

        let selections =
            [
                for key, text in snd metadata do
                    yield key, fun () -> copyText text
                for KeyValue(key, reader) in presentation.readers do
                    match key with
                    | ReaderKey.Panel(_, _, _, Some slot) when reader.Selection.IsSome && reader.SelectedText <> "" ->
                        yield scope.key (PanelWidgets.readerKey slot), fun () -> copyReader key
                    | _ -> ()
            ]

        let copy =
            selections
            |> List.tryFind (fun (key, _) -> key = focused)
            |> Option.orElseWith (fun () -> List.tryHead selections)
            |> Option.map (fun (_, copy) -> hintButton "copy-selection" "Copy selection" copy)

        let controls =
            [
                yield hintButton "escape" dismissLabel dismiss
                yield! Option.toList copy
                for retry in Option.toList retry do
                    yield hintButton "retry-copy" "Retry copy" retry
            ]

        let reserved = List.sumBy UiMeasure.width controls
        let wrappedControls = Ui.flow controls

        let keybarHeight =
            if reserved <= width then
                1
            else
                UiMeasure.height wrappedControls width

        let inset = Ui.pad 2 2 0 0

        let body = Ui.vertical presentation.body |> inset
        let total = UiMeasure.height body width
        let actions = List.map inset presentation.pinnedActions
        let actionHeight = actions |> List.sumBy (fun bar -> UiMeasure.height bar width)
        let headerHeight = UiMeasure.height heading width

        let height =
            match presentation.surface with
            | PanelSurface.Fullscreen
            | PanelSurface.Sheet -> height
            | PanelSurface.Dock compactMaxRows ->
                min (defaultArg compactMaxRows height) (min height (total + actionHeight + headerHeight + keybarHeight))

        let visibleActions =
            min actionHeight (max 0 (height - headerHeight - 1 - keybarHeight))

        let bodyHeight = max 1 (height - visibleActions - headerHeight - keybarHeight)

        let actions =
            if visibleActions = actionHeight then
                actions
            elif visibleActions = 0 then
                []
            else
                [
                    Ui.vertical actions
                    |> Ui.scroll
                    |> Ui.key (scope.key "action-scroll")
                    |> Ui.fixedHeight visibleActions
                ]

        let configure (bindings: Bindings) =
            TerminalKeys.configureNavigation bindings
            TerminalKeys.bindAction bindings KeyActionId.PanelDismiss dismiss
            presentation.bindShortcuts bindings

        let content =
            body
            |> Ui.scroll
            |> Ui.focusable
            |> Ui.skipVertical
            |> Ui.key (scope.key "scroll")
            |> Ui.fill
            |> Ui.bind configure

        let range =
            if total > bodyHeight then
                let bounds =
                    { Rect.Empty with
                        Width = width
                        Height = bodyHeight
                    }

                let arranged = UiLayout.arrange view focused content bounds bounds
                let top = arranged.Bounds.Y - arranged.Children.Head.Bounds.Y
                $"{(top + 1)}–{(min total (top + bodyHeight))}/{total}"
            else
                fst metadata
                |> List.tryHead
                |> Option.map (fun (first, last, count) -> $"{first}–{last}/{count}")
                |> Option.defaultValue ""

        let keybar =
            if reserved > width then
                wrappedControls
            else
                let available = width - reserved

                let range =
                    if
                        range <> ""
                        && UiLayout.lineWidth footerStatus + TextWidth.measure range + 2 <= available
                    then
                        (if footerStatus.IsEmpty then " " else "") + range + " "
                    else
                        ""

                let columns = available - TextWidth.measure range

                Ui.horizontal
                    [
                        yield
                            PanelWidgets.keybarRule palette columns presentation.hint footerStatus
                            |> Ui.fillWidth
                        if range <> "" then
                            yield Ui.text range |> Ui.fixedWidth (TextWidth.measure range)
                        yield! controls
                    ]

        Ui.vertical
            [
                yield heading
                yield content
                yield! actions
                yield keybar |> Ui.key (scope.key "keybar") |> Ui.fixedHeight keybarHeight
            ]
        |> Ui.fixedHeight height
        |> Ui.inRegion FocusRegion.Panel
        |> Ui.focusScope
        |> Ui.bind configure
