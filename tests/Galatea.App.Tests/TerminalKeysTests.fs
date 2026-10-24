module Galatea.App.TerminalKeysTests

open Expecto
open Galatea.Terminal
open Galatea.Tui

let private focus =
    { new IFocusControl with
        member _.FocusNext() = ()
        member _.FocusPrevious() = ()
        member _.Focus _ = () }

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
        [ testCase "control activation follows every configured key and keeps the pointer"
          <| fun () ->
              let target = bindings ()
              let mutable activated = 0
              let activate () = activated <- activated + 1
              target.Bind(KeyPress.Of Key.Enter, activate, "activate")
              target.Bind(KeyPress.Of Key.Space, activate, "activate")
              target.Click <- Some(fun _ -> activate ())

              let selected =
                  { ClientPreferences.defaults with
                      bindings = ClientPreferences.defaults.bindings.Add(KeyActionId.PanelAccept, [ "Ctrl+P"; "F9" ]) }

              TerminalKeys.configureControl selected target
              Expect.isFalse (has Key.Enter none target) "old Enter activation removed"
              Expect.isFalse (has Key.Space none target) "old Space activation removed"
              press (Key.Character "P") ctrl target
              press (Key.Function 9) none target
              Expect.equal activated 2 "both configured shortcuts activate"
              Expect.isSome target.Click "pointer activation retained"
          testCase "editor replaces defaults and retains ordinary navigation"
          <| fun () ->
              let target = bindings ()
              target.Bind(KeyPress.Of Key.Enter, ignore, "newline")
              target.Bind(KeyPress.Of Key.Tab, ignore)
              target.Bind(KeyPress.Of(Key.Character "Z", ctrl), ignore)
              target.Bind(KeyPress.Of Key.Left, ignore)

              let selected =
                  { ClientPreferences.defaults with
                      bindings =
                          ClientPreferences.defaults.bindings
                              .Add(KeyActionId.ComposerUndo, [ "Ctrl+Q" ])
                              .Add(KeyActionId.PanelNextControl, [ "Ctrl+N" ]) }

              let editor = TextEditor "abc"
              TerminalKeys.configureEditing selected editor ignore ignore ignore ignore target
              Expect.isFalse (has Key.Enter none target) "Enter reserved for configured send/accept"
              Expect.isFalse (has Key.Tab none target) "editor Tab does not insert indentation"
              Expect.isTrue (has (Key.Character "Z") ctrl target) "an unconfigured chord stays with the control"
              Expect.isTrue (has (Key.Character "Q") ctrl target) "configured Undo bound"
              Expect.isTrue (has (Key.Character "N") ctrl target) "configured focus-next bound"
              Expect.isTrue (has Key.Left none target) "ordinary arrow editing retained"
              TerminalKeys.configureEditorAccept selected ignore target
              Expect.isTrue (has Key.Enter none target) "panel accept rebound to editor"
          testCase "legacy terminal aliases bind the keys those terminals send"
          <| fun () ->
              let selected =
                  { ClientPreferences.defaults with
                      bindings =
                          ClientPreferences.defaults.bindings
                              .Add(KeyActionId.PanelAccept, [ "Ctrl+M" ])
                              .Add(KeyActionId.PanelNextControl, [ "Ctrl+I" ]) }

              let mutable accepted = false
              let editorBindings = bindings ()
              TerminalKeys.configureEditorAccept selected (fun () -> accepted <- true) editorBindings
              press Key.Enter none editorBindings
              Expect.isTrue accepted "Ctrl+M receives the Enter event"

              let navigationBindings = bindings ()
              TerminalKeys.configureNavigation selected navigationBindings
              Expect.isTrue (has Key.Tab none navigationBindings) "Ctrl+I receives Tab"
              Expect.isTrue (has (Key.Character "I") ctrl navigationBindings) "enhanced keyboards report Ctrl+I itself"

              for chord, key in [ "Ctrl+m", Key.Enter; "Ctrl+j", Key.Enter; "Ctrl+h", Key.Backspace ] do
                  let target = bindings ()

                  TerminalKeys.configureEditorAccept
                      { selected with
                          bindings = selected.bindings.Add(KeyActionId.PanelAccept, [ chord ]) }
                      ignore
                      target

                  Expect.isTrue (has key none target) (chord + " binds its legacy key")
          testCase "custom root shortcut replaces an editor built-in"
          <| fun () ->
              let selected =
                  { ClientPreferences.defaults with
                      bindings = ClientPreferences.defaults.bindings.Add(KeyActionId.ApplicationHelp, [ "Ctrl+Y" ]) }

              let target = bindings ()
              target.Bind(KeyPress.Of(Key.Character "Y", ctrl), ignore)
              let editor = TextEditor "draft"
              TerminalKeys.configureEditing selected editor ignore ignore ignore ignore target
              Expect.isFalse (has (Key.Character "Y") ctrl target) "root action is no longer shadowed by editor"
          testCase "line deletion stops at the newline boundary"
          <| fun () ->
              let mutable editor = TextEditor "first\nsecond"
              let target = bindings ()

              let configure () =
                  TerminalKeys.configureEditing
                      ClientPreferences.defaults
                      editor
                      (fun next -> editor <- next)
                      ignore
                      ignore
                      ignore
                      target

              editor <- editor.SetCursor 6
              configure ()
              press (Key.Character "U") ctrl target
              Expect.equal editor.Text "first\nsecond" "Ctrl+U at line start leaves newline intact"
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
              Expect.equal editor.Text "first\nsecond" "Ctrl+_ undoes it" ]
