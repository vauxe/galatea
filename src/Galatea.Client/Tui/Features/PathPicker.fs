namespace Galatea.Tui

open Galatea.Terminal

open PanelWidgets

module internal PathPickerView =
    let private label folder row =
        let branches =
            row.ancestorsContinue
            |> List.map (fun continues -> if continues then "│ " else "  ")
            |> String.concat ""

        let branch = if row.last then "└─" else "├─"

        let prefix, suffix =
            match row.entry.kind with
            | PathEntryKind.Directory -> (if row.expanded then "▾ " else "▸ "), "/"
            | PathEntryKind.LinkedDirectory -> "↪ ", "/"
            | PathEntryKind.File when folder -> "· ", ""
            | PathEntryKind.File -> "  ", ""

        branches + branch + prefix + row.entry.name + suffix

    let view
        (context: PanelRenderContext<PathPickerAction>)
        headerWidth
        focused
        dismiss
        copy
        (picker: PathPickerState)
        =
        let dispatch = context.dispatch
        let focusFilter () = dispatch PathPickerAction.FocusFilter
        let focusList () = dispatch PathPickerAction.FocusList

        let note value =
            Ui.spans Wrap [ [ TerminalTheme.secondary context.palette (safeDisplay value) ] ]

        let controlKey = PanelKeys.button PanelKind.PathPicker >> context.scope.key
        let select = PathPickerAction.Select >> dispatch

        let renderList height rows =
            if List.isEmpty rows then
                note (
                    if picker.reading.IsSome || picker.notice.IsSome then
                        ""
                    else
                        "No matching items."
                )
                |> Ui.focusable
                |> Ui.key (context.scope.key PathPicker.listKey.terminalKey)
                |> Ui.bind TerminalKeys.configureControl
                |> Ui.fixedHeight 1
            else
                PanelWidgets.listWithKey
                    (context.scope.key PathPicker.listKey.terminalKey)
                    height
                    picker.selectedPath
                    select
                    rows

        let bindTree (bindings: Bindings) =
            bindings.Bind("/", focusFilter)
            let up = bindings.TryFind(KeyPress.Of Key.Up)

            bindings.Bind(
                KeyPress.Of Key.Up,
                fun () ->
                    if bindings.SelectedListIndex() |> Option.forall ((=) 0) then
                        bindings.Focus.Focus(controlKey "path-home")
                    else
                        up |> Option.iter (fun run -> run ())
            )

        let rows = PathPicker.tree picker.filter.Text picker |> List.toArray

        let control button title enabled action =
            if enabled then
                Ui.button title (fun () -> dispatch action)
                |> Ui.key (controlKey button)
                |> Ui.bind TerminalKeys.configureControl
                |> Ui.bind (fun bindings ->
                    bindings.Bind(KeyPress.Of Key.Up, focusFilter)
                    bindings.Bind("/", focusFilter)

                    bindings.Bind(KeyPress.Of Key.Down, focusList))
            else
                note ("[" + title + "]")
                |> Ui.key (controlKey button)
                |> Ui.fixedWidth (TextWidth.measure title + 2)

        let busy = picker.reading.IsSome
        let root = picker.root
        let folder = picker.options.kind = PathPickerKind.Folder

        let actionBar compact =
            let toggle button active onLabel offLabel action =
                control button (if active then onLabel else offLabel) true action
                |> Ui.fixedWidth (max (TextWidth.measure onLabel) (TextWidth.measure offLabel) + 2)

            [
                yield control "path-home" "Home" true PathPickerAction.Home

                if folder then
                    let title = if compact then "Select folder" else "Select this folder"

                    yield control "path-select-folder" title (not busy && root.IsSome) PathPickerAction.SelectFolder

                if picker.options.clearable then
                    yield control "path-clear" "Clear" true PathPickerAction.Clear

                let hide, show =
                    if compact then
                        "Dots−", "Dots+"
                    else
                        "Hide dotfiles", "Show dotfiles"

                yield toggle "path-hidden" picker.showHidden hide show PathPickerAction.ToggleHidden

                if not folder then
                    let matching, all =
                        if compact then
                            "Match", "All"
                        else
                            "Matching files", "All files"

                    yield toggle "path-all-files" picker.showAllFiles matching all PathPickerAction.ToggleAllFiles
            ]

        let navigation =
            [
                if not picker.back.IsEmpty then
                    control "path-back" "Back" true PathPickerAction.Back
                if not picker.forward.IsEmpty then
                    control "path-forward" "Forward" true PathPickerAction.Forward
            ]

        let controls = actionBar false

        let bar =
            let primary =
                if List.sumBy UiMeasure.width controls + controls.Length - 1 <= context.width then
                    controls
                else
                    actionBar true

            buttons (primary @ navigation)

        let status =
            if busy then
                "Reading local filesystem…"
            elif
                root |> Option.exists _.truncated
                || picker.expanded |> Map.exists (fun _ listing -> listing.truncated)
            then
                $"Listing truncated to %d{PathPicker.maximumEntries} entries per folder. Enter a path to jump directly."
            elif root.IsSome && (rows |> Array.forall ((=) PathTreeItem.Parent)) then
                "No entries match."
            else
                match picker.options.kind with
                | PathPickerKind.Folder -> "Files marked · are previews. Use Select this folder to confirm."
                | PathPickerKind.File [] -> "Files"
                | PathPickerKind.File extensions -> "Files · " + String.concat ", " extensions

        let body =
            [
                yield
                    note (
                        root
                        |> Option.map (fun listing ->
                            "⌂  "
                            + ClientChrome.abbreviate (max 1 (context.width - 3)) (safeDisplay listing.directory))
                        |> Option.defaultValue "⌂  Local filesystem"
                    )

                yield bar

                yield
                    match picker.notice with
                    | Some notice ->
                        Ui.spans
                            Wrap
                            [
                                [
                                    Ui.span (safeDisplay notice) (TerminalTheme.foreground context.palette.Attention)
                                ]
                            ]
                    | None -> note status

                if rows.Length > 0 then
                    yield
                        rows
                        |> Array.map (fun item ->
                            let name, action =
                                match item with
                                | PathTreeItem.Parent -> "../", PathPickerAction.Parent
                                | PathTreeItem.Entry row -> label folder row, PathPickerAction.Activate row.entry.path

                            PathPicker.treeKey item, name, (fun () -> dispatch action))
                        |> Array.toList
                        |> renderList (max 1 (context.height - UiMeasure.height bar context.width - 2))
                        |> Ui.bind (fun bindings ->
                            bindTree bindings

                            let current () =
                                bindings.SelectedListIndex()
                                |> Option.bind (fun index -> Array.tryItem index rows)
                                |> Option.bind (function
                                    | PathTreeItem.Parent -> None
                                    | PathTreeItem.Entry row -> Some row)

                            let operate key action =
                                TerminalKeys.bindPress bindings (KeyPress.Of key) (fun () ->
                                    current () |> Option.iter (action >> dispatch))

                            operate Key.Right (fun row -> PathPickerAction.Expand row.entry.path)
                            operate Key.Left (fun row -> PathPickerAction.Collapse row.entry.path)

                            operate Key.Space (fun row ->
                                if row.expanded then
                                    PathPickerAction.Collapse row.entry.path
                                else
                                    PathPickerAction.Expand row.entry.path)

                            TerminalKeys.bindPress bindings (KeyPress.Of Key.Backspace) (fun () ->
                                dispatch PathPickerAction.Parent))

                else
                    yield renderList 1 [] |> Ui.bind bindTree
            ]

        let title = "◇ Choose " + picker.options.label
        let editor = picker.filter

        let header =
            if focused = Some(context.scope.key PathPicker.filterKey) then
                let hairline = TerminalTheme.foreground context.palette.Hairline
                let prefix = ClientChrome.abbreviate (max 1 (headerWidth - 15)) (title + " · ")

                Ui.horizontal
                    [
                        Ui.spans Clip [ [ Ui.decoration "── " hairline; Ui.span prefix Style.Default ] ]
                        |> Ui.fixedWidth (3 + TextWidth.measure prefix)
                        PanelWidgets.filterEntry
                            context.palette
                            (context.scope.key PathPicker.filterKey)
                            editor
                            (PathPickerAction.EditFilter >> dispatch)
                            dismiss
                            (fun () -> dispatch PathPickerAction.SubmitInput)
                            focusList
                            copy
                        Ui.spans Clip [ [ Ui.decoration " ──" hairline ] ] |> Ui.fixedWidth 3
                    ]
                |> Ui.fixedHeight 1
            else
                let title =
                    if editor.Text = "" then
                        title
                    else
                        title + " · ⌕ " + editor.Text

                let filter =
                    ClientChrome.hintControl
                        context.palette
                        (context.scope.key "filter-hint")
                        "/ filter/path"
                        focusFilter

                Ui.horizontal
                    [
                        rule context.palette (headerWidth - UiMeasure.width filter) title ""
                        |> Ui.fillWidth
                        filter
                    ]
                |> Ui.fixedHeight 1

        {
            surface = PanelSurface.Sheet
            header = PanelHeader.FilterBar header
            body = body
            pinnedActions = []
            readers = Map.empty
            hint = "↑↓ move · Enter open/choose · ←→ expand · / filter/path"
            bindShortcuts =
                fun bindings ->
                    for key, action in
                        [
                            "Alt+Left", PathPickerAction.Back
                            "Alt+[", PathPickerAction.Back
                            "Alt+Right", PathPickerAction.Forward
                            "Alt+]", PathPickerAction.Forward
                            "Alt+Home", PathPickerAction.Home
                            "Alt+H", PathPickerAction.ToggleHidden
                            "Alt+A", PathPickerAction.ToggleAllFiles
                        ] do
                        bindings.Bind(key, fun () -> dispatch action)
        }
