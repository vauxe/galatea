module Galatea.App.TerminalKeysTests

open System
open Expecto
open Galatea.Tui
open Hex1b.Documents
open Hex1b.Input
open Hex1b.Widgets

let private chord key modifiers (bindings: InputBindingsBuilder) =
    bindings.Bindings
    |> Seq.filter (fun item ->
        item.IsSingleKey
        && item.FirstStep.Key = key
        && item.FirstStep.Modifiers = modifiers)
    |> Seq.toList

let private noModifiers = Hex1bModifiers.None
let private control = Hex1bModifiers.Control

let private press key modifiers (bindings: InputBindingsBuilder) =
    let binding = chord key modifiers bindings |> List.exactlyOne
    binding.ExecuteAsync(Unchecked.defaultof<InputBindingActionContext>).GetAwaiter().GetResult()

let tests =
    testList
        "terminal keys"
        [ testCase "button activation follows every configured key and keeps mouse"
          <| fun () ->
              let bindings = InputBindingsBuilder()
              bindings.Key(Hex1bKey.Enter).Triggers(ButtonWidget.Activate, Action ignore)
              bindings.Key(Hex1bKey.Spacebar).Triggers(ButtonWidget.Activate)

              bindings.Mouse(MouseButton.Left).Triggers(ButtonWidget.Activate, Action ignore)
              |> ignore

              let selected =
                  { ClientPreferences.defaults with
                      bindings = ClientPreferences.defaults.bindings.Add("panel.accept", [ "Ctrl+P"; "F9" ]) }

              TerminalKeys.configureControl selected ButtonWidget.Activate bindings
              Expect.isEmpty (chord Hex1bKey.Enter noModifiers bindings) "old Enter activation removed"
              Expect.isEmpty (chord Hex1bKey.Spacebar noModifiers bindings) "old Space activation removed"
              Expect.equal (chord Hex1bKey.P control bindings).Length 1 "first shortcut bound"
              Expect.equal (chord Hex1bKey.F9 noModifiers bindings).Length 1 "second shortcut bound"
              Expect.equal bindings.MouseBindings.Count 1 "mouse activation retained"
          testCase "generic list uses the same action ID for rebinding"
          <| fun () ->
              Expect.equal ListWidget<string>.Activate (ActionId("ListWidget.Activate")) "generic list action ID"
              let bindings = InputBindingsBuilder()
              bindings.Key(Hex1bKey.Enter).Triggers(ListWidget<string>.Activate, Action ignore)
              bindings.Key(Hex1bKey.Spacebar).Triggers(ListWidget<string>.Activate)

              let selected =
                  { ClientPreferences.defaults with
                      bindings = ClientPreferences.defaults.bindings.Add("panel.accept", [ "Ctrl+P" ]) }

              TerminalKeys.configureControl selected ListWidget<string>.Activate bindings
              Expect.isEmpty (chord Hex1bKey.Enter noModifiers bindings) "old list Enter removed"
              Expect.equal (chord Hex1bKey.P control bindings).Length 1 "configured list key bound"
          testCase "editor replaces defaults and retains ordinary navigation"
          <| fun () ->
              let bindings = InputBindingsBuilder()
              bindings.Key(Hex1bKey.Enter).Action(Action ignore)
              bindings.Key(Hex1bKey.Tab).Action(Action ignore)
              bindings.Ctrl().Key(Hex1bKey.Z).Action(Action ignore)
              bindings.Key(Hex1bKey.LeftArrow).Action(Action ignore)

              let selected =
                  { ClientPreferences.defaults with
                      bindings =
                          ClientPreferences.defaults.bindings
                              .Add("composer.undo", [ "Ctrl+Q" ])
                              .Add("panel.next-control", [ "Ctrl+N" ]) }

              let editor = EditorState(Hex1bDocument "abc")
              TerminalKeys.configureEditing selected editor ignore ignore ignore bindings
              Expect.isEmpty (chord Hex1bKey.Enter noModifiers bindings) "Enter reserved for configured send/accept"
              Expect.isEmpty (chord Hex1bKey.Tab noModifiers bindings) "editor Tab does not insert indentation"
              Expect.isEmpty (chord Hex1bKey.Z control bindings) "old framework Undo removed"
              Expect.equal (chord Hex1bKey.Q control bindings).Length 1 "configured Undo bound"
              Expect.equal (chord Hex1bKey.N control bindings).Length 1 "configured focus-next bound"
              Expect.equal (chord Hex1bKey.LeftArrow noModifiers bindings).Length 1 "ordinary arrow editing retained"
              TerminalKeys.configureEditorAccept selected ignore bindings
              Expect.equal (chord Hex1bKey.Enter noModifiers bindings).Length 1 "panel accept rebound to editor"
          testCase "legacy terminal aliases bind their actual physical keys"
          <| fun () ->
              let selected =
                  { ClientPreferences.defaults with
                      bindings =
                          ClientPreferences.defaults.bindings
                              .Add("panel.accept", [ "Ctrl+M" ])
                              .Add("panel.next-control", [ "Ctrl+I" ]) }

              let mutable accepted = false
              let editorBindings = InputBindingsBuilder()
              TerminalKeys.configureEditorAccept selected (fun () -> accepted <- true) editorBindings
              press Hex1bKey.Enter noModifiers editorBindings
              Expect.isTrue accepted "Ctrl+M receives the Enter event"

              let navigationBindings = InputBindingsBuilder()
              TerminalKeys.configureNavigation selected navigationBindings
              Expect.equal (chord Hex1bKey.Tab noModifiers navigationBindings).Length 1 "Ctrl+I receives Tab"
              Expect.isEmpty (chord Hex1bKey.I control navigationBindings) "unreachable Ctrl+I key not installed"

              let lower =
                  { selected with
                      bindings = selected.bindings.Add("panel.accept", [ "Ctrl+m" ]) }

              let lowerBindings = InputBindingsBuilder()
              TerminalKeys.configureEditorAccept lower ignore lowerBindings
              Expect.equal (chord Hex1bKey.Enter noModifiers lowerBindings).Length 1 "lowercase alias binds Enter"

              let lineFeed =
                  { selected with
                      bindings = selected.bindings.Add("panel.accept", [ "Ctrl+j" ]) }

              let lineFeedBindings = InputBindingsBuilder()
              TerminalKeys.configureEditorAccept lineFeed ignore lineFeedBindings
              Expect.equal (chord Hex1bKey.Enter noModifiers lineFeedBindings).Length 1 "Ctrl+j binds Enter"

              let backspace =
                  { selected with
                      bindings = selected.bindings.Add("panel.accept", [ "Ctrl+h" ]) }

              let backspaceBindings = InputBindingsBuilder()
              TerminalKeys.configureEditorAccept backspace ignore backspaceBindings

              Expect.equal (chord Hex1bKey.Backspace noModifiers backspaceBindings).Length 1 "Ctrl+h binds Backspace"
          testCase "custom root shortcut replaces an editor built-in"
          <| fun () ->
              let selected =
                  { ClientPreferences.defaults with
                      bindings = ClientPreferences.defaults.bindings.Add("application.help", [ "Ctrl+Y" ]) }

              let bindings = InputBindingsBuilder()
              bindings.Ctrl().Key(Hex1bKey.Y).Action(Action ignore)
              let editor = EditorState(Hex1bDocument "draft")
              TerminalKeys.configureEditing selected editor ignore ignore ignore bindings
              Expect.isEmpty (chord Hex1bKey.Y control bindings) "root action is no longer shadowed by editor"
          testCase "line deletion stops at the newline boundary"
          <| fun () ->
              let editor = EditorState(Hex1bDocument "first\nsecond")
              let bindings = InputBindingsBuilder()
              TerminalKeys.configureEditing ClientPreferences.defaults editor ignore ignore ignore bindings
              editor.SetCursorPosition(DocumentOffset 6, false)
              press Hex1bKey.U control bindings
              Expect.equal (editor.Document.GetText()) "first\nsecond" "Ctrl+U at line start leaves newline intact"
              editor.SetCursorPosition(DocumentOffset 5, false)
              press Hex1bKey.K control bindings
              Expect.equal (editor.Document.GetText()) "first\nsecond" "Ctrl+K at line end leaves newline intact"
              editor.SetCursorPosition(DocumentOffset 9, false)
              press Hex1bKey.U control bindings
              Expect.equal (editor.Document.GetText()) "first\nond" "Ctrl+U removes text on current line" ]
