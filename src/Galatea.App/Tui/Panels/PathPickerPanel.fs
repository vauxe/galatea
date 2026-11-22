namespace Galatea.Tui

open System.IO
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

        let rows =
            PathPicker.rows (ClientEditors.pageText panel PanelField.PathFilter "") picker
            |> List.toArray

        let selected =
            panel.listSelections.TryFind PathPicker.listKey
            |> Option.bind (fun path -> rows |> Array.tryFind (fun row -> row.entry.path = path))
            |> Option.orElseWith (fun () -> Array.tryHead rows)

        let control button title enabled action =
            if enabled then
                renderButton frame button title (fun () -> dispatch action)
            else
                renderMenuHint frame ("[" + title + "]")
                |> Ui.fixedWidth (TextWidth.measure title + 2)

        let busy = picker.reading.IsSome
        let root = picker.root
        let folder = picker.target.kind = PathPickerKind.Folder

        let status =
            if busy then
                "Reading local filesystem…"
            elif
                root |> Option.exists _.truncated
                || picker.expanded |> Map.exists (fun _ listing -> listing.truncated)
            then
                sprintf
                    "Listing truncated to %d entries per folder. Enter a path to jump directly."
                    PathPicker.maximumEntries
            elif rows.Length = 0 && root.IsSome then
                "No entries match."
            else
                match picker.target.kind with
                | PathPickerKind.Folder -> "Files marked · are previews. Use Select this folder to confirm."
                | PathPickerKind.File extensions -> "Files · " + String.concat ", " extensions

        [ yield
              renderMenuHint
                  frame
                  (root
                   |> Option.map (fun listing ->
                       "⌂  "
                       + ClientChrome.abbreviate (max 1 (frame.width - 3)) (safeDisplay listing.directory))
                   |> Option.defaultValue "⌂  Local filesystem")

          yield
              renderEditorRowWith
                  frame
                  (Some(fun () -> dispatch PathPickerAction.SubmitInput))
                  PanelField.PathFilter
                  "Filter / Path"
                  "Filter names or paste an absolute path / ~/…"
                  (ClientEditors.pageEditor panel PanelField.PathFilter "")
                  (fun editor -> renderChangePage frame (PanelAction.SetField(PanelField.PathFilter, editor)))

          yield
              buttons
                  [ control PanelButton.PathBack "Back" (not picker.back.IsEmpty) PathPickerAction.Back
                    control PanelButton.PathForward "Forward" (not picker.forward.IsEmpty) PathPickerAction.Forward
                    control
                        PanelButton.PathParent
                        "Parent"
                        (root
                         |> Option.exists (fun listing -> Path.GetDirectoryName listing.directory <> null))
                        PathPickerAction.Parent
                    control PanelButton.PathHome "Home" true PathPickerAction.Home ]

          yield
              buttons
                  [ if folder then
                        yield
                            control
                                PanelButton.PathSelectFolder
                                "Select this folder"
                                (not busy && root.IsSome)
                                PathPickerAction.SelectFolder

                    if picker.target.clearable then
                        let title =
                            if PathPicker.motion picker.target.field then
                                "Clear (off)"
                            else
                                "Clear"

                        yield control PanelButton.PathClear title true PathPickerAction.Clear

                    if PathPicker.motion picker.target.field then
                        yield control PanelButton.PathAuthored "Authored (PMX physics)" true PathPickerAction.Authored ]

          yield
              buttons
                  [ yield
                        control
                            PanelButton.PathHidden
                            (if picker.showHidden then
                                 "Hide dotfiles"
                             else
                                 "Show dotfiles")
                            true
                            PathPickerAction.ToggleHidden
                        |> Ui.fixedWidth (TextWidth.measure "Show dotfiles" + 2)

                    if not folder then
                        yield
                            control
                                PanelButton.PathAllFiles
                                (if picker.showAllFiles then
                                     "Matching files"
                                 else
                                     "All files")
                                true
                                PathPickerAction.ToggleAllFiles
                            |> Ui.fixedWidth (TextWidth.measure "Matching files" + 2) ]

          yield
              match panel.notice with
              | Some notice ->
                  Ui.spans
                      Ellipsis
                      [ [ Ui.span (safeDisplay notice) (TerminalTheme.foreground frame.palette.Attention) ] ]
                  |> Ui.fixedHeight 1
              | None -> renderMenuHint frame status

          if rows.Length > 0 then
              yield
                  rows
                  |> Array.map (fun row ->
                      row.entry.path, label folder row, (fun () -> dispatch (PathPickerAction.Activate row.entry.path)))
                  |> Array.toList
                  |> renderPathTree frame
                  |> Ui.bind (fun bindings ->
                      let current () =
                          bindings.SelectedListIndex()
                          |> Option.bind (fun index -> Array.tryItem index rows)

                      let operate keys action =
                          for key in keys do
                              TerminalKeys.bindPress bindings (KeyPress.Of key) (fun () ->
                                  current () |> Option.iter (action >> dispatch))

                      operate [ Key.Right ] (fun row -> PathPickerAction.Expand row.entry.path)
                      operate [ Key.Left ] (fun row -> PathPickerAction.Collapse row.entry.path)

                      operate [ Key.Space ] (fun row ->
                          if row.expanded then
                              PathPickerAction.Collapse row.entry.path
                          else
                              PathPickerAction.Expand row.entry.path)

                      TerminalKeys.bindPress bindings (KeyPress.Of Key.Backspace) (fun () ->
                          dispatch PathPickerAction.Parent))

          for row in Option.toList selected do
              let file = row.entry.kind = PathEntryKind.File

              if not (folder && file) then
                  yield
                      buttons
                          [ yield
                                control
                                    PanelButton.PathActivate
                                    (if file then "Choose file" else "Open folder")
                                    (not busy)
                                    (PathPickerAction.Activate row.entry.path)

                            if row.entry.kind = PathEntryKind.Directory then
                                let title, action =
                                    if row.expanded then
                                        "Collapse", PathPickerAction.Collapse row.entry.path
                                    else
                                        "Expand", PathPickerAction.Expand row.entry.path

                                yield control PanelButton.PathExpand title (not busy) action ]

          yield renderMenuHint frame "Enter open/choose · ←→ branches · Alt+←/→ history · Esc cancel" ]
