namespace Galatea.Tui

open Galatea.Terminal

/// Legacy terminals send some Ctrl chords as the bytes of named keys, so a
/// binding for one also needs the key those terminals actually report.
module TerminalInput =
    let mapPress (press: KeyPress) =
        if press.Modifiers = Modifiers.Ctrl then
            match press.Key with
            | Key.Character("I" | "i") -> KeyPress.Of Key.Tab
            | Key.Character("J" | "j" | "M" | "m") -> KeyPress.Of Key.Enter
            | Key.Character("H" | "h") -> KeyPress.Of Key.Backspace
            | _ -> press
        else
            press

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
    | OpenExternalEditor
    | PasteImage
    | PanelAccept
    | PanelDismiss
    | PanelNextControl
    | PanelPreviousControl
    | ConversationSelect
    | ConversationClearSelection
    | OmniPalette
    | ToggleUiOverlay
    | OpenModelPicker
    | PromptHistory
    | SpaceBack
    | EmptySpaceBack
    | SpaceForward
    | SpacePrevious
    | SpaceNext

[<RequireQualifiedAccess>]
type KeyScope =
    | Composer
    | Panel
    | Conversation
    | Global

type ClientKeyAction =
    {
        id: KeyActionId
        scope: KeyScope
        label: string
        presses: KeyPress list
        keys: string list
    }

/// The fixed key bindings of the terminal client.
module ClientKeys =
    let private action id scope label presses =
        {
            id = id
            scope = scope
            label = label
            presses = presses
            keys = presses |> List.map KeyChord.format
        }

    let private ctrl character =
        KeyPress.Of(Key.Character character, Modifiers.Ctrl)

    let private alt character =
        KeyPress.Of(Key.Character character, Modifiers.Alt)

    let private altKey key = KeyPress.Of(key, Modifiers.Alt)

    let actions =
        [
            action KeyActionId.ComposerSend KeyScope.Composer "Send or execute" [ KeyPress.Of Key.Enter ]
            action
                KeyActionId.ComposerNewline
                KeyScope.Composer
                "Insert newline"
                [
                    KeyPress.Of(Key.Enter, Modifiers.Shift)
                    KeyPress.Of(Key.Enter, Modifiers.Alt)
                ]
            action KeyActionId.ComposerInterrupt KeyScope.Composer "Interrupt, clear input, or quit" [ ctrl "C" ]
            action KeyActionId.ComposerExit KeyScope.Composer "Exit or delete forward" [ ctrl "D" ]
            action KeyActionId.ComposerStartLine KeyScope.Composer "Start of line" [ ctrl "A" ]
            action KeyActionId.ComposerEndLine KeyScope.Composer "End of line" [ ctrl "E" ]
            action KeyActionId.ComposerDeleteBefore KeyScope.Composer "Delete before cursor" [ ctrl "U" ]
            action KeyActionId.ComposerDeleteAfter KeyScope.Composer "Delete after cursor" [ ctrl "K" ]
            action KeyActionId.ComposerDeleteWord KeyScope.Composer "Delete previous word" [ ctrl "W" ]
            action KeyActionId.ComposerUndo KeyScope.Composer "Undo editor change" [ ctrl "_" ]
            action KeyActionId.OpenExternalEditor KeyScope.Composer "Edit draft in external editor" [ ctrl "G" ]
            action KeyActionId.PasteImage KeyScope.Composer "Paste image from clipboard" [ ctrl "V" ]
            action KeyActionId.PanelAccept KeyScope.Panel "Apply focused action" [ KeyPress.Of Key.Enter ]
            action KeyActionId.PanelDismiss KeyScope.Panel "Dismiss panel" [ KeyPress.Of Key.Escape ]
            action KeyActionId.PanelNextControl KeyScope.Panel "Next control" [ KeyPress.Of Key.Tab ]
            action
                KeyActionId.PanelPreviousControl
                KeyScope.Panel
                "Previous control"
                [ KeyPress.Of(Key.Tab, Modifiers.Shift) ]
            action
                KeyActionId.ConversationSelect
                KeyScope.Conversation
                "Start or finish selection"
                [ KeyPress.Of Key.Space ]
            action
                KeyActionId.ConversationClearSelection
                KeyScope.Conversation
                "Clear selection"
                [ KeyPress.Of Key.Escape ]
            action KeyActionId.OmniPalette KeyScope.Global "Open command palette" [ ctrl "P" ]
            action KeyActionId.ToggleUiOverlay KeyScope.Global "Toggle avatar UI overlay" [ alt "V" ]
            action KeyActionId.OpenModelPicker KeyScope.Global "Open model picker" [ alt "P" ]
            action KeyActionId.PromptHistory KeyScope.Composer "Search prompt history" [ ctrl "R" ]
            action KeyActionId.SpaceBack KeyScope.Global "Back or open Hub" [ altKey Key.Left ]
            action KeyActionId.EmptySpaceBack KeyScope.Composer "Back from an empty composer" [ KeyPress.Of Key.Left ]
            action KeyActionId.SpaceForward KeyScope.Global "Open selection or enter child" [ altKey Key.Right ]
            action KeyActionId.SpacePrevious KeyScope.Global "Previous group, session, or sibling" [ altKey Key.Up ]
            action KeyActionId.SpaceNext KeyScope.Global "Next group, session, or sibling" [ altKey Key.Down ]
        ]

    let private actionsById =
        actions |> List.map (fun item -> item.id, item) |> Map.ofList

    let pressesFor id = actionsById[id].presses
    let keysFor id = actionsById[id].keys

    let avatarDisplayHint = "m display"
    let stageColorHint = "c color"
    let companionNextHint = "Tab next"

    let composerPresses =
        actions
        |> List.filter (fun item -> item.scope = KeyScope.Composer && item.id <> KeyActionId.EmptySpaceBack)
        |> List.collect _.presses
        |> List.distinct


/// Shared key bindings for the composer and panel controls. Controls install
/// their defaults before these configurators run.
module TerminalKeys =
    let configurePointerCopy copy (bindings: Bindings) =
        bindings.OnEditorPointerSelection <- Some copy

    /// Bind a key press. A legacy alias such as Ctrl+M also binds the named key
    /// those terminals send, while enhanced keyboards report the press itself.
    let bindPress (bindings: Bindings) (press: KeyPress) action =
        let physical = TerminalInput.mapPress press
        bindings.Bind(physical, action)

        if physical <> press then
            bindings.Bind(press, action)

    /// Bind a chord string, expanding legacy terminal aliases alongside enhanced chords.
    let bind (bindings: Bindings) (chord: string) action =
        KeyChord.tryParse chord
        |> Option.iter (fun press -> bindPress bindings press action)

    let private removePress (bindings: Bindings) (press: KeyPress) =
        bindings.Remove(TerminalInput.mapPress press)
        bindings.Remove(press)

    let bindAction bindings id action =
        for press in ClientKeys.pressesFor id do
            bindPress bindings press action

    let private bindStageKey (bindings: Bindings) (letter: string) action =
        let key = Key.Character(KeyChord.character letter)
        bindings.Bind(KeyPress.Of key, action)
        bindings.Bind(KeyPress.Of(key, Modifiers.Shift), action)

    let bindOptionV (bindings: Bindings) action =
        bindings.Bind(KeyPress.Of(Key.Character "√"), action, BindingRole.StandaloneText)

    let configureStage (bindings: Bindings) display color reset =
        let actions =
            [
                yield "m", display
                yield "c", color
                for action in Option.toList reset do
                    yield "r", action
            ]

        for letter, action in actions do
            bindStageKey bindings letter action

        bindings.Text <-
            Some(fun text ->
                actions
                |> List.tryFind (fun (letter, _) ->
                    System.String.Equals(letter, text, System.StringComparison.OrdinalIgnoreCase))
                |> Option.iter (fun (_, action) -> action ())

                text <> "√")

        bindings.Paste <- Some(fun _ -> true)

    /// Install focus traversal on any panel container or focusable control.
    /// Interrupt stays with the root handler; Tab and Shift+Tab move focus.
    let configureNavigation (bindings: Bindings) =
        for id in
            [
                KeyActionId.ComposerInterrupt
                KeyActionId.OmniPalette
                KeyActionId.ToggleUiOverlay
                KeyActionId.PanelNextControl
                KeyActionId.PanelPreviousControl
            ] do
            for press in ClientKeys.pressesFor id do
                removePress bindings press

        bindAction bindings KeyActionId.PanelNextControl bindings.Focus.FocusNext
        bindAction bindings KeyActionId.PanelPreviousControl bindings.Focus.FocusPrevious

    /// Rebind a button or list activation to the accept keys, keeping its
    /// pointer handling.
    let configureControl (bindings: Bindings) =
        let activate = bindings.RoleAction BindingRole.Activate
        bindings.RemoveRole BindingRole.Activate
        configureNavigation bindings
        activate |> Option.iter (bindAction bindings KeyActionId.PanelAccept)

    /// Panel text fields have their own accept callback.
    let configureEditorAccept accept (bindings: Bindings) =
        for press in ClientKeys.pressesFor KeyActionId.PanelAccept do
            removePress bindings press

        bindAction bindings KeyActionId.PanelAccept accept

    let configureLineEditing (editor: TextEditor) onChange (bindings: Bindings) =
        bindings.Bind(KeyPress.Of(Key.Character "B", Modifiers.Alt), fun () -> onChange (editor.MoveWordLeft()))
        bindings.Bind(KeyPress.Of(Key.Character "F", Modifiers.Alt), fun () -> onChange (editor.MoveWordRight()))
        bindAction bindings KeyActionId.ComposerStartLine (fun () -> onChange (editor.MoveLineStart()))
        bindAction bindings KeyActionId.ComposerEndLine (fun () -> onChange (editor.MoveLineEnd()))
        bindAction bindings KeyActionId.ComposerDeleteBefore (fun () -> onChange (editor.DeleteToLineStart()))
        bindAction bindings KeyActionId.ComposerDeleteAfter (fun () -> onChange (editor.DeleteToLineEnd()))
        bindAction bindings KeyActionId.ComposerDeleteWord (fun () -> onChange (editor.DeleteWordBackward()))

    let configureEditing (editor: TextEditor) onChange interrupt exit dismiss (bindings: Bindings) =
        for press in ClientKeys.composerPresses do
            removePress bindings press

        for press in ClientKeys.pressesFor KeyActionId.PanelDismiss do
            removePress bindings press

        configureNavigation bindings
        bindAction bindings KeyActionId.ComposerInterrupt interrupt
        bindAction bindings KeyActionId.ComposerExit exit
        bindAction bindings KeyActionId.ComposerNewline (fun () -> onChange (editor.Insert "\n"))
        configureLineEditing editor onChange bindings
        bindAction bindings KeyActionId.ComposerUndo (fun () -> onChange (editor.Undo()))
        bindAction bindings KeyActionId.PanelDismiss dismiss

    let configurePanelEditing (editor: TextEditor) onChange dismiss copy bindings =
        configureEditing editor onChange dismiss (fun () -> onChange (editor.DeleteForward())) dismiss bindings
        configurePointerCopy copy bindings

    let configureVerticalFocus (bindings: Bindings) =
        bindings.Bind(KeyPress.Of Key.Up, fun () -> bindings.Focus.FocusVertical -1)
        bindings.Bind(KeyPress.Of Key.Down, fun () -> bindings.Focus.FocusVertical 1)

    let configurePanelEntry editor onChange dismiss copy accept bindings =
        configurePanelEditing editor onChange dismiss copy bindings
        Option.iter (fun action -> configureEditorAccept action bindings) accept
        configureVerticalFocus bindings
