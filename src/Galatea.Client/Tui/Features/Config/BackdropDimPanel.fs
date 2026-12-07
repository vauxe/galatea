namespace Galatea.Tui

open System
open System.Globalization
open Galatea.Terminal

open PanelWidgets

module internal BackdropDimPanel =
    let presentation frame =
        let field = FormField.BackdropDim
        let editor = ClientEditors.pageEditor frame.panel field ""

        let save () =
            send frame (PanelMsg.BackdropDim BackdropDimMsg.Save)

        let change next =
            renderChangePage frame (PanelAction.SetField(field, next))

        let step delta () =
            let current =
                match Int32.TryParse(editor.Text, NumberStyles.Integer, CultureInfo.InvariantCulture) with
                | true, value -> Math.Clamp(value, 0, 100)
                | _ -> ClientState.backdropDim frame.state

            change (editor.Replace(string<int>(Math.Clamp(current + delta, 0, 100))))

        PanelContent.build {
            renderEditorRowWith
                true
                frame
                (Some save)
                (entryKey frame.panel field)
                false
                "Percent (0–100)"
                ""
                editor
                change
                (fun bindings ->
                    bindings.Bind(KeyPress.Of Key.Left, step -5)
                    bindings.Bind(KeyPress.Of Key.Right, step 5))
        }
        |> PanelWidgets.present
            (PanelSurface.Dock None)
            (PanelHeader.Title("Backdrop dim", ""))
            "←→ step · Enter/Ctrl+S save"
            (fun bindings -> TerminalKeys.bind bindings "Ctrl+S" save)
