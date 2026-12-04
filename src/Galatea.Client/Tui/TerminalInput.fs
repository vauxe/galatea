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

    let mapChord chord =
        match KeyChord.tryParse chord with
        | Some press ->
            let mapped = mapPress press
            if mapped = press then chord else KeyChord.format mapped
        | None -> chord
