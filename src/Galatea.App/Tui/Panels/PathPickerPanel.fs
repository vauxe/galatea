namespace Galatea.Tui

open Galatea.Terminal

open PanelControls

module internal PathPickerPanel =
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

    let view (frame: PanelRenderFrame) (picker: PathPickerState) =
        let panel = frame.panel

        let dispatch action =
            renderDispatch frame (ClientAction.PathPicker action)

        let focusFilter () =
            renderDispatch frame (ClientAction.FocusPanelFilter PanelField.PathFilter)

        let bindTree (bindings: Bindings) =
            bindings.Bind("/", focusFilter)
            let up = bindings.TryFind(KeyPress.Of Key.Up)

            bindings.Bind(
                KeyPress.Of Key.Up,
                fun () ->
                    if bindings.SelectedListIndex() |> Option.forall ((=) 0) then
                        bindings.Focus.Focus(PanelControlKey.button panel.name PanelButton.PathHome)
                    else
                        up |> Option.iter (fun run -> run ())
            )

        let rows =
            PathPicker.tree (ClientEditors.pageText panel PanelField.PathFilter "") picker
            |> List.toArray

        let control button title enabled action =
            if enabled then
                renderButton frame button title (fun () -> dispatch action)
                |> Ui.bind (fun bindings ->
                    bindings.Bind(KeyPress.Of Key.Up, focusFilter)
                    bindings.Bind("/", focusFilter)

                    bindings.Bind(
                        KeyPress.Of Key.Down,
                        fun () -> renderDispatch frame (ClientAction.FocusPanelList PanelListSlot.Main)
                    ))
            else
                mutedNote frame ("[" + title + "]")
                |> Ui.key (PanelControlKey.button panel.name button)
                |> Ui.fixedWidth (TextWidth.measure title + 2)

        let busy = picker.reading.IsSome
        let root = picker.root
        let folder = picker.target.kind = PathPickerKind.Folder

        let actionBar compact =
            let toggle button active onLabel offLabel action =
                control button (if active then onLabel else offLabel) true action
                |> Ui.fixedWidth (max (TextWidth.measure onLabel) (TextWidth.measure offLabel) + 2)

            [ yield control PanelButton.PathHome "Home" true PathPickerAction.Home

              if folder then
                  let title = if compact then "Select folder" else "Select this folder"

                  yield
                      control PanelButton.PathSelectFolder title (not busy && root.IsSome) PathPickerAction.SelectFolder

              if picker.target.clearable then
                  yield control PanelButton.PathClear "Clear" true PathPickerAction.Clear

              let hide, show =
                  if compact then
                      "Dots−", "Dots+"
                  else
                      "Hide dotfiles", "Show dotfiles"

              yield toggle PanelButton.PathHidden picker.showHidden hide show PathPickerAction.ToggleHidden

              if not folder then
                  let matching, all =
                      if compact then
                          "Match", "All"
                      else
                          "Matching files", "All files"

                  yield toggle PanelButton.PathAllFiles picker.showAllFiles matching all PathPickerAction.ToggleAllFiles ]

        let navigation =
            [ if not picker.back.IsEmpty then
                  control PanelButton.PathBack "Back" true PathPickerAction.Back
              if not picker.forward.IsEmpty then
                  control PanelButton.PathForward "Forward" true PathPickerAction.Forward ]

        let controls = actionBar false

        let bar =
            let primary =
                if List.sumBy UiMeasure.width controls + controls.Length - 1 <= frame.width then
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
                match picker.target.kind with
                | PathPickerKind.Folder -> "Files marked · are previews. Use Select this folder to confirm."
                | PathPickerKind.File [] -> "Files"
                | PathPickerKind.File extensions -> "Files · " + String.concat ", " extensions

        PanelContent.build {

            yield
                mutedNote
                    frame
                    (root
                     |> Option.map (fun listing ->
                         "⌂  "
                         + ClientChrome.abbreviate (max 1 (frame.width - 3)) (safeDisplay listing.directory))
                     |> Option.defaultValue "⌂  Local filesystem")

            yield bar

            yield
                match panel.notice with
                | Some notice ->
                    Ui.spans
                        Ellipsis
                        [ [ Ui.span (safeDisplay notice) (TerminalTheme.foreground frame.palette.Attention) ] ]
                    |> Ui.fixedHeight 1
                | None -> mutedNote frame status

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
                    |> renderList
                        { frame with
                            height = frame.height - UiMeasure.height bar frame.width + 1 }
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
                yield renderList frame [] |> Ui.bind bindTree

            yield renderMenuHint frame "↑↓ move · Enter open/choose · ←→ expand · / filter/path · Esc cancel"
        }
