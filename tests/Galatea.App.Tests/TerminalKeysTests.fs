module Galatea.App.TerminalKeysTests

open Expecto
open Galatea.Terminal
open Galatea.Tui

let private focus =
    { new IFocusControl with
        member _.FocusNext() = ()
        member _.FocusPrevious() = ()
        member _.FocusVertical _ = ()
        member _.FocusHorizontal _ = ()
        member _.Focus _ = ()
    }

let private bindings () = Bindings(focus)

let private has key modifiers (target: Bindings) =
    (target.TryFind { Key = key; Modifiers = modifiers }).IsSome

let private press key modifiers (target: Bindings) =
    match target.TryFind { Key = key; Modifiers = modifiers } with
    | Some action -> action ()
    | None -> failtestf "No binding for %A %A" modifiers key

let private none = Modifiers.None
let private ctrl = Modifiers.Ctrl

let tests =
    testList
        "terminal keys/unit"
        [
            testCase "control activation follows the accept key and keeps the pointer"
            <| fun () ->
                let target = bindings ()
                let mutable activated = 0
                let activate () = activated <- activated + 1
                target.Bind(KeyPress.Of Key.Enter, activate, BindingRole.Activate)
                target.Bind(KeyPress.Of Key.Space, activate, BindingRole.Activate)
                target.Click <- Some(fun _ -> activate ())
                TerminalKeys.configureControl target
                Expect.isFalse (has Key.Space none target) "built-in Space activation removed"
                press Key.Enter none target
                Expect.equal activated 1 "Enter activates"
                Expect.isSome target.Click "pointer activation retained"
            testCase "editor replaces defaults and retains ordinary navigation"
            <| fun () ->
                let target = bindings ()
                target.Bind(KeyPress.Of Key.Enter, ignore, BindingRole.Newline)
                target.Bind(KeyPress.Of(Key.Character "Z", ctrl), ignore)
                target.Bind(KeyPress.Of Key.Left, ignore)
                let editor = TextEditor "abc"
                TerminalKeys.configureEditing editor ignore ignore ignore ignore target
                Expect.isFalse (has Key.Enter none target) "Enter reserved for send/accept"
                Expect.isTrue (has Key.Tab none target) "Tab moves focus"
                Expect.isTrue (has (Key.Character "Z") ctrl target) "an unassigned chord stays with the control"
                Expect.isTrue (has (Key.Character "W") ctrl target) "word deletion bound"
                Expect.isTrue (has Key.Left none target) "ordinary arrow editing retained"
                TerminalKeys.configureEditorAccept ignore target
                Expect.isTrue (has Key.Enter none target) "panel accept rebound to editor"
            testCase "Alt+B and Alt+F move by word in the focused editor"
            <| fun () ->
                let mutable editor = TextEditor "first second"
                let target = bindings ()

                let move key =
                    TerminalKeys.configureLineEditing editor (fun next -> editor <- next) target
                    press (Key.Character key) Modifiers.Alt target

                move "B"
                Expect.equal editor.Cursor 6 "moves to start of second word"
                move "B"
                Expect.equal editor.Cursor 0 "moves to start of first word"
                move "F"
                Expect.equal editor.Cursor 5 "moves to end of first word"
                Expect.equal editor.Text "first second" "motion preserves text"

            testCase "spatial shortcuts register modified arrows without reserving bare Left in editors"
            <| fun () ->
                for id, key in
                    [
                        KeyActionId.SpaceBack, Key.Left
                        KeyActionId.SpaceForward, Key.Right
                        KeyActionId.SpacePrevious, Key.Up
                        KeyActionId.SpaceNext, Key.Down
                    ] do
                    Expect.equal
                        (ClientKeys.pressesFor id)
                        [ KeyPress.Of(key, Modifiers.Alt) ]
                        "help lists the actual chord"

                Expect.equal
                    (ClientKeys.pressesFor KeyActionId.EmptySpaceBack)
                    [ KeyPress.Of Key.Left ]
                    "help lists the empty-composer chord"

                Expect.isFalse
                    (List.contains (KeyPress.Of Key.Left) ClientKeys.composerPresses)
                    "ordinary text fields retain Left"
            testCase "legacy terminal aliases bind the keys those terminals send"
            <| fun () ->
                for chord, key in
                    [
                        "Ctrl+M", Key.Enter
                        "Ctrl+m", Key.Enter
                        "Ctrl+j", Key.Enter
                        "Ctrl+I", Key.Tab
                        "Ctrl+h", Key.Backspace
                    ] do
                    let target = bindings ()
                    TerminalKeys.bind target chord ignore
                    Expect.isTrue (has key none target) (chord + " binds its legacy key")

                let target = bindings ()
                TerminalKeys.bind target "Ctrl+I" ignore
                Expect.isTrue (has (Key.Character "I") ctrl target) "enhanced keyboards report Ctrl+I itself"
            testCase "root interrupt replaces an editor built-in"
            <| fun () ->
                let target = bindings ()
                let mutable interrupted = false
                target.Bind(KeyPress.Of(Key.Character "C", ctrl), ignore)
                let editor = TextEditor "draft"

                TerminalKeys.configureEditing editor ignore (fun () -> interrupted <- true) ignore ignore target

                press (Key.Character "C") ctrl target
                Expect.isTrue interrupted "Ctrl+C reaches the interrupt action"
            testCase "Ctrl+U walks backwards through logical lines while Ctrl+K preserves their newlines"
            <| fun () ->
                let mutable editor = TextEditor "first\nsecond"
                let target = bindings ()

                let configure () =
                    TerminalKeys.configureEditing editor (fun next -> editor <- next) ignore ignore ignore target

                editor <- editor.SetCursor 6
                configure ()
                press (Key.Character "U") ctrl target
                Expect.equal editor.Text "firstsecond" "Ctrl+U at line start removes the preceding newline"
                editor <- editor.Undo()
                editor <- editor.SetCursor 5
                configure ()
                press (Key.Character "K") ctrl target
                Expect.equal editor.Text "first\nsecond" "Ctrl+K at line end leaves newline intact"
                editor <- editor.SetCursor 9
                configure ()
                press (Key.Character "U") ctrl target
                Expect.equal editor.Text "first\nond" "Ctrl+U removes text on current line"
                configure ()
                press (Key.Character "_") ctrl target
                Expect.equal editor.Text "first\nsecond" "Ctrl+_ undoes it"
        ]
