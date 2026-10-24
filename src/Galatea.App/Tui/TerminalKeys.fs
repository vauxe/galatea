namespace Galatea.Tui

open Galatea.Terminal

/// Shared key bindings for the composer and panel controls. Controls install
/// their defaults before these configurators run.
module TerminalKeys =
    /// Bind a preference chord. A legacy alias such as Ctrl+M also binds the
    /// named key those terminals send, and enhanced keyboards report the chord.
    let bind (bindings: Bindings) chord action =
        let physical = TerminalInput.mapChord chord
        bindings.Bind(physical, action)

        if physical <> chord then
            bindings.Bind(chord, action)

    let private removeChord (bindings: Bindings) chord =
        bindings.Remove(TerminalInput.mapChord chord: string)
        bindings.Remove(chord: string)

    let private configured preferences name =
        ClientPreferences.bindingsFor preferences name

    let private removeRootShortcuts preferences (bindings: Bindings) =
        // Root actions must not be swallowed by a control's built-in binding.
        // Validation keeps them distinct from every configured local action.
        for definition in ClientPreferences.actions do
            if
                definition.scope = KeyScope.Application
                || List.contains
                    definition.id
                    [ KeyActionId.ComposerInterrupt
                      KeyActionId.PanelNextControl
                      KeyActionId.PanelPreviousControl ]
            then
                for chord in configured preferences definition.id do
                    removeChord bindings chord

    /// Install focus traversal on any panel container or focusable control.
    /// Tab and Shift+Tab are removed first, so a changed shortcut does not
    /// leave the previous key active.
    let configureNavigation preferences (bindings: Bindings) =
        removeRootShortcuts preferences bindings
        removeChord bindings "Tab"
        removeChord bindings "Shift+Tab"

        for chord in configured preferences KeyActionId.PanelNextControl do
            bind bindings chord bindings.Focus.FocusNext

        for chord in configured preferences KeyActionId.PanelPreviousControl do
            bind bindings chord bindings.Focus.FocusPrevious

    /// Rebind a button or list activation to the configured accept keys,
    /// keeping its pointer handling.
    let configureControl preferences (bindings: Bindings) =
        let activate = bindings.Action "activate"
        bindings.RemoveAction "activate"
        configureNavigation preferences bindings

        activate
        |> Option.iter (fun action ->
            for chord in configured preferences KeyActionId.PanelAccept do
                bind bindings chord action)

    /// Panel text fields have their own accept callback.
    let configureEditorAccept preferences accept (bindings: Bindings) =
        removeChord bindings "Enter"

        for chord in configured preferences KeyActionId.PanelAccept do
            bind bindings chord accept

    let configureEditing preferences (editor: TextEditor) onChange interrupt exit dismiss (bindings: Bindings) =
        let action name callback =
            for chord in configured preferences name do
                bind bindings chord callback

        for definition in
            ClientPreferences.actions
            |> List.filter (fun item -> item.scope = KeyScope.Composer) do
            for chord in definition.defaultKeys do
                removeChord bindings chord

        removeChord bindings "Esc"
        configureNavigation preferences bindings
        action KeyActionId.ComposerInterrupt interrupt
        action KeyActionId.ComposerExit exit
        action KeyActionId.ComposerNewline (fun () -> onChange (editor.Insert "\n"))
        action KeyActionId.ComposerStartLine (fun () -> onChange (editor.MoveLineStart()))
        action KeyActionId.ComposerEndLine (fun () -> onChange (editor.MoveLineEnd()))
        action KeyActionId.ComposerDeleteBefore (fun () -> onChange (editor.DeleteToLineStart()))
        action KeyActionId.ComposerDeleteAfter (fun () -> onChange (editor.DeleteToLineEnd()))
        action KeyActionId.ComposerDeleteWord (fun () -> onChange (editor.DeleteWordBackward()))
        action KeyActionId.ComposerUndo (fun () -> onChange (editor.Undo()))
        action KeyActionId.PanelDismiss dismiss
