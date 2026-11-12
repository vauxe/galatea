namespace Galatea.Tui

open Galatea.Terminal

[<RequireQualifiedAccess>]
type KeyActionId =
    | ComposerSend
    | ComposerNewline
    | ComposerInterrupt
    | ComposerExit
    | ComposerStartLine
    | ComposerEndLine
    | ComposerDeleteBefore
    | ComposerDeleteAfter
    | ComposerDeleteWord
    | ComposerUndo
    | PanelAccept
    | PanelDismiss
    | PanelNextControl
    | PanelPreviousControl
    | ConversationSelect
    | ConversationClearSelection

[<RequireQualifiedAccess>]
type KeyScope =
    | Composer
    | Panel
    | Conversation

type ClientKeyAction =
    { id: KeyActionId
      scope: KeyScope
      label: string
      keys: string list }

/// The fixed key bindings of the terminal client.
module ClientKeys =
    let private action id scope label keys =
        { id = id
          scope = scope
          label = label
          keys = keys }

    let actions =
        [ action KeyActionId.ComposerSend KeyScope.Composer "Send or execute" [ "Enter" ]
          action KeyActionId.ComposerNewline KeyScope.Composer "Insert newline" [ "Alt+Enter" ]
          action KeyActionId.ComposerInterrupt KeyScope.Composer "Interrupt, clear input, or quit" [ "Ctrl+C" ]
          action KeyActionId.ComposerExit KeyScope.Composer "Exit or delete forward" [ "Ctrl+D" ]
          action KeyActionId.ComposerStartLine KeyScope.Composer "Start of line" [ "Ctrl+A" ]
          action KeyActionId.ComposerEndLine KeyScope.Composer "End of line" [ "Ctrl+E" ]
          action KeyActionId.ComposerDeleteBefore KeyScope.Composer "Delete before cursor" [ "Ctrl+U" ]
          action KeyActionId.ComposerDeleteAfter KeyScope.Composer "Delete after cursor" [ "Ctrl+K" ]
          action KeyActionId.ComposerDeleteWord KeyScope.Composer "Delete previous word" [ "Ctrl+W" ]
          action KeyActionId.ComposerUndo KeyScope.Composer "Undo editor change" [ "Ctrl+_" ]
          action KeyActionId.PanelAccept KeyScope.Panel "Apply focused action" [ "Enter" ]
          action KeyActionId.PanelDismiss KeyScope.Panel "Dismiss panel" [ "Esc" ]
          action KeyActionId.PanelNextControl KeyScope.Panel "Next control" [ "Tab" ]
          action KeyActionId.PanelPreviousControl KeyScope.Panel "Previous control" [ "Shift+Tab" ]
          action KeyActionId.ConversationSelect KeyScope.Conversation "Start or finish selection" [ "Space" ]
          action KeyActionId.ConversationClearSelection KeyScope.Conversation "Clear selection" [ "Esc" ] ]

    let keysFor id =
        actions |> List.find (fun action -> action.id = id) |> _.keys

/// Shared key bindings for the composer and panel controls. Controls install
/// their defaults before these configurators run.
module TerminalKeys =
    /// Bind a chord. A legacy alias such as Ctrl+M also binds the named key
    /// those terminals send, and enhanced keyboards report the chord.
    let bind (bindings: Bindings) chord action =
        let physical = TerminalInput.mapChord chord
        bindings.Bind(physical, action)

        if physical <> chord then
            bindings.Bind(chord, action)

    let private removeChord (bindings: Bindings) chord =
        bindings.Remove(TerminalInput.mapChord chord: string)
        bindings.Remove(chord: string)

    let private bindAction bindings id action =
        for chord in ClientKeys.keysFor id do
            bind bindings chord action

    /// Install focus traversal on any panel container or focusable control.
    /// Interrupt stays with the root handler; Tab and Shift+Tab move focus.
    let configureNavigation (bindings: Bindings) =
        for id in
            [ KeyActionId.ComposerInterrupt
              KeyActionId.PanelNextControl
              KeyActionId.PanelPreviousControl ] do
            for chord in ClientKeys.keysFor id do
                removeChord bindings chord

        bindAction bindings KeyActionId.PanelNextControl bindings.Focus.FocusNext
        bindAction bindings KeyActionId.PanelPreviousControl bindings.Focus.FocusPrevious

    /// Rebind a button or list activation to the accept keys, keeping its
    /// pointer handling.
    let configureControl (bindings: Bindings) =
        let activate = bindings.Action "activate"
        bindings.RemoveAction "activate"
        configureNavigation bindings
        activate |> Option.iter (bindAction bindings KeyActionId.PanelAccept)

    /// Panel text fields have their own accept callback.
    let configureEditorAccept accept (bindings: Bindings) =
        removeChord bindings "Enter"
        bindAction bindings KeyActionId.PanelAccept accept

    let configureEditing (editor: TextEditor) onChange interrupt exit dismiss (bindings: Bindings) =
        for definition in ClientKeys.actions |> List.filter (fun item -> item.scope = KeyScope.Composer) do
            for chord in definition.keys do
                removeChord bindings chord

        removeChord bindings "Esc"
        configureNavigation bindings
        bindAction bindings KeyActionId.ComposerInterrupt interrupt
        bindAction bindings KeyActionId.ComposerExit exit
        bindAction bindings KeyActionId.ComposerNewline (fun () -> onChange (editor.Insert "\n"))
        bindAction bindings KeyActionId.ComposerStartLine (fun () -> onChange (editor.MoveLineStart()))
        bindAction bindings KeyActionId.ComposerEndLine (fun () -> onChange (editor.MoveLineEnd()))
        bindAction bindings KeyActionId.ComposerDeleteBefore (fun () -> onChange (editor.DeleteToLineStart()))
        bindAction bindings KeyActionId.ComposerDeleteAfter (fun () -> onChange (editor.DeleteToLineEnd()))
        bindAction bindings KeyActionId.ComposerDeleteWord (fun () -> onChange (editor.DeleteWordBackward()))
        bindAction bindings KeyActionId.ComposerUndo (fun () -> onChange (editor.Undo()))
        bindAction bindings KeyActionId.PanelDismiss dismiss
