namespace Galatea.Tui

open System
open Hex1b
open Hex1b.Documents
open Hex1b.Input
open Hex1b.Widgets

/// Shared key bindings for the composer and panel controls. Hex1b supplies
/// each widget's defaults before these configurators run.
module TerminalKeys =
    let private parse chord =
        let parts = (TerminalInput.mapChord chord).Split('+')
        let name = parts[parts.Length - 1]

        let key =
            match name with
            | "Esc" -> Hex1bKey.Escape
            | "Up" -> Hex1bKey.UpArrow
            | "Down" -> Hex1bKey.DownArrow
            | "Left" -> Hex1bKey.LeftArrow
            | "Right" -> Hex1bKey.RightArrow
            | "Space" -> Hex1bKey.Spacebar
            | "_" -> Hex1bKey.OemMinus
            | value when value.Length = 1 && Char.IsAsciiDigit value[0] -> Enum.Parse<Hex1bKey>("D" + value)
            | value -> Enum.Parse<Hex1bKey>(value, true)

        let modifiers =
            parts
            |> Array.take (parts.Length - 1)
            |> Array.fold
                (fun flags name ->
                    flags
                    ||| (match name with
                         | "Ctrl" -> Hex1bModifiers.Control
                         | "Alt" -> Hex1bModifiers.Alt
                         | "Shift" -> Hex1bModifiers.Shift
                         | _ -> Hex1bModifiers.None))
                Hex1bModifiers.None

        key, modifiers, parts |> Array.take (parts.Length - 1)

    let step (bindings: InputBindingsBuilder) chord =
        let key, modifiers, names = parse chord
        bindings.Remove(key, modifiers)
        let mutable result = bindings.Key key

        for name in names do
            result <-
                match name with
                | "Ctrl" -> result.Ctrl()
                | "Alt" -> result.Alt()
                | "Shift" -> result.Shift()
                | _ -> result

        result

    let bind (bindings: InputBindingsBuilder) chord action =
        (step bindings chord).Action(Action action)

    let private removeChord (bindings: InputBindingsBuilder) chord =
        let key, modifiers, _ = parse chord
        bindings.Remove(key, modifiers)

    let private configured preferences name =
        ClientPreferences.bindingsFor preferences name

    let private removeRootShortcuts preferences (bindings: InputBindingsBuilder) =
        // Root actions must not be swallowed by a widget's built-in binding.
        // Validation keeps them distinct from every configured local action.
        for definition in ClientPreferences.actions do
            if
                definition.scope = "application"
                || List.contains definition.id [ "composer.interrupt"; "panel.next-control"; "panel.previous-control" ]
            then
                for chord in configured preferences definition.id do
                    removeChord bindings chord

    let private navigateFocus direction (context: InputBindingActionContext) =
        if direction > 0 then
            context.FocusNext() |> ignore
        else
            context.FocusPrevious() |> ignore

    /// Install focus traversal on any panel container or focusable control.
    /// This also removes Hex1b's default Tab traversal, so a changed shortcut
    /// does not leave its previous key active.
    let configureNavigation preferences (bindings: InputBindingsBuilder) =
        removeRootShortcuts preferences bindings
        removeChord bindings "Tab"
        removeChord bindings "Shift+Tab"

        for chord in configured preferences "panel.next-control" do
            (step bindings chord).Action(Action<InputBindingActionContext>(navigateFocus 1))

        for chord in configured preferences "panel.previous-control" do
            (step bindings chord).Action(Action<InputBindingActionContext>(navigateFocus -1))

    /// Rebind a Button or List activation without removing its mouse binding.
    /// Both Enter and Space are default activation keys in Hex1b, so remove
    /// every built-in key binding for the action before installing preferences.
    let configureControl preferences actionId (bindings: InputBindingsBuilder) =
        let defaults = bindings.GetBindings(actionId) |> Seq.toArray

        for binding in defaults do
            let first = binding.FirstStep
            bindings.Remove(first.Key, first.Modifiers)

        configureNavigation preferences bindings

        for chord in configured preferences "panel.accept" do
            (step bindings chord).Triggers(actionId)

    /// Panel text fields have their own accept callback rather than a built-in
    /// Hex1b activation action.
    let configureEditorAccept preferences accept (bindings: InputBindingsBuilder) =
        removeChord bindings "Enter"

        for chord in configured preferences "panel.accept" do
            bind bindings chord accept

    let configureEditing preferences (editor: EditorState) interrupt exit dismiss (bindings: InputBindingsBuilder) =
        let action name callback =
            for chord in configured preferences name do
                bind bindings chord callback

        let lineBoundary last =
            let text = editor.Document.GetText()
            let position = editor.Cursor.Position.Value

            let start =
                if position = 0 then
                    0
                else
                    text.LastIndexOf('\n', position - 1) + 1

            let ending = text.IndexOf('\n', position)

            if last then
                (if ending < 0 then text.Length else ending)
            else
                start

        let boundary last extend =
            editor.SetCursorPosition(DocumentOffset(lineBoundary last), extend)

        for definition in ClientPreferences.actions |> List.filter (fun item -> item.scope = "composer") do
            for chord in definition.defaultKeys do
                removeChord bindings chord

        // Hex1b's Ctrl+Z still invokes Undo after composer.undo is rebound
        // unless it is explicitly removed. Arrow, Home and End editing remain.
        removeChord bindings "Ctrl+Z"
        removeChord bindings "Esc"
        configureNavigation preferences bindings
        action "composer.interrupt" interrupt
        action "composer.exit" exit
        action "composer.newline" (fun () -> editor.InsertText "\n")
        action "composer.start-line" (fun () -> boundary false false)
        action "composer.end-line" (fun () -> boundary true false)

        action "composer.delete-before" (fun () ->
            if editor.Cursor.Position.Value > lineBoundary false then
                boundary false true
                editor.DeleteBackward())

        action "composer.delete-after" (fun () ->
            if editor.Cursor.Position.Value < lineBoundary true then
                boundary true true
                editor.DeleteForward())

        action "composer.delete-word" (fun () -> editor.DeleteWordBackward())
        action "composer.undo" (fun () -> editor.Undo())
        action "panel.dismiss" dismiss
