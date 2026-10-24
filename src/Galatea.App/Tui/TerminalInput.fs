namespace Galatea.Tui

/// Legacy terminals send some Ctrl chords as the bytes of named keys, so a
/// binding for one also needs the key those terminals actually report.
module TerminalInput =
    let mapChord chord =
        match chord with
        | "Ctrl+I"
        | "Ctrl+i" -> "Tab"
        | "Ctrl+J"
        | "Ctrl+j"
        | "Ctrl+M"
        | "Ctrl+m" -> "Enter"
        | "Ctrl+H"
        | "Ctrl+h" -> "Backspace"
        | _ -> chord
