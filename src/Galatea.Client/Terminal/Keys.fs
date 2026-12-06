namespace Galatea.Terminal

open System
open System.Globalization

[<Flags>]
type Modifiers =
    | None = 0
    | Shift = 1
    | Alt = 2
    | Ctrl = 4
    | Super = 8

/// A key independent of the bytes that reported it. `Character` holds one
/// printable character; ASCII letters are uppercase, so Ctrl+a and Ctrl+A are
/// the same chord.
[<RequireQualifiedAccess>]
type Key =
    | Character of string
    | Enter
    | Tab
    | Backspace
    | Escape
    | Space
    | Up
    | Down
    | Left
    | Right
    | Home
    | End
    | PageUp
    | PageDown
    | Insert
    | Delete
    | Function of int

/// A key with its modifiers, such as Ctrl+C or Shift+Tab.
[<Struct>]
type KeyPress =
    {
        Key: Key
        Modifiers: Modifiers
    }

    static member Of(key, ?modifiers) =
        {
            Key = key
            Modifiers = defaultArg modifiers Modifiers.None
        }

/// The text form of key presses, as written in key-binding preferences:
/// modifiers in the order Ctrl, Alt, Shift, Super, then the key name.
module KeyChord =
    let private keyName key =
        match key with
        | Key.Character text -> text
        | Key.Function number -> "F" + number.ToString(CultureInfo.InvariantCulture)
        | Key.Enter -> "Enter"
        | Key.Tab -> "Tab"
        | Key.Backspace -> "Backspace"
        | Key.Escape -> "Esc"
        | Key.Space -> "Space"
        | Key.Up -> "Up"
        | Key.Down -> "Down"
        | Key.Left -> "Left"
        | Key.Right -> "Right"
        | Key.Home -> "Home"
        | Key.End -> "End"
        | Key.PageUp -> "PageUp"
        | Key.PageDown -> "PageDown"
        | Key.Insert -> "Insert"
        | Key.Delete -> "Delete"

    let private names =
        [
            Key.Enter
            Key.Tab
            Key.Backspace
            Key.Escape
            Key.Space
            Key.Up
            Key.Down
            Key.Left
            Key.Right
            Key.Home
            Key.End
            Key.PageUp
            Key.PageDown
            Key.Insert
            Key.Delete
        ]
        |> List.map (fun key -> key, keyName key)

    let private modifierNames =
        [
            Modifiers.Ctrl, "Ctrl"
            Modifiers.Alt, "Alt"
            Modifiers.Shift, "Shift"
            Modifiers.Super, "Super"
        ]

    /// The canonical character for a key: uppercase for ASCII letters.
    let character (text: string) =
        if text.Length = 1 && Char.IsAsciiLetterLower text[0] then
            text.ToUpperInvariant()
        else
            text

    let format (press: KeyPress) =
        let prefix =
            modifierNames
            |> List.filter (fun (flag, _) -> press.Modifiers.HasFlag flag)
            |> List.map snd

        String.concat "+" (prefix @ [ keyName press.Key ])

    /// Parse a chord such as "Ctrl+Alt+Shift+F12", "Alt+Enter", or "Ctrl+_".
    /// A trailing "+" names the plus key itself.
    let tryParse (text: string) =
        if String.IsNullOrEmpty text then
            None
        else
            let parts =
                if text.EndsWith("++", StringComparison.Ordinal) then
                    Array.append (text.Substring(0, text.Length - 2).Split('+')) [| "+" |]
                elif text = "+" then
                    [| "+" |]
                else
                    text.Split('+')

            let name = parts[parts.Length - 1]

            let modifiers =
                parts
                |> Array.take (parts.Length - 1)
                |> Array.fold
                    (fun state part ->
                        match state, modifierNames |> List.tryFind (fun (_, value) -> value = part) with
                        | Some flags, Some(flag, _) when not ((flags: Modifiers).HasFlag flag) -> Some(flags ||| flag)
                        | _ -> None)
                    (Some Modifiers.None)

            let key =
                match names |> List.tryFind (fun (_, value) -> value = name) with
                | Some(key, _) -> Some key
                | None when name.Length = 1 && not (Char.IsControl name[0]) && name <> " " ->
                    Some(Key.Character(character name))
                | None when name.Length > 1 && name.StartsWith('F') ->
                    match Int32.TryParse(name.Substring 1, NumberStyles.None, CultureInfo.InvariantCulture) with
                    | true, number when number >= 1 && number <= 24 -> Some(Key.Function number)
                    | _ -> None
                | None -> None

            match modifiers, key with
            | Some modifiers, Some key -> Some { Key = key; Modifiers = modifiers }
            | _ -> None
