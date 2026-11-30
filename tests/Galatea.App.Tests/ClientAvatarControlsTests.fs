module Galatea.App.ClientAvatarControlsTests

open Galatea.App.AvatarDirectorFixture
open System
open System.Collections.Concurrent
open System.Diagnostics
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open SkiaSharp
open Galatea.Avatar
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui
open Galatea.App.TerminalInteractionTests

open Galatea.App.ClientAvatarFixture

let private hiddenInputTests =
    testList
        "hidden stage input"
        [ for pmx in [ false; true ] do
              testCaseTask (
                  if pmx then
                      "PMX consumes ordinary input and binds stage keys"
                  else
                      "2D consumes ordinary input and binds stage keys"
              )
              <| fun () ->
                  task {
                      use packs = new Packs()
                      use companion = new CompanionView(Some packs.Directory, ignore)
                      use renderer = new Renderer()

                      let options =
                          { Model = "/tmp/test.pmx"
                            Display = AvatarDisplay.Cell CellDisplay.Chars
                            Color = StageColor.Color }

                      use view = new AvatarView(options, renderer, ignore)

                      let avatar =
                          { (if pmx then
                                 AvatarInteraction.create options
                             else
                                 interaction) with
                              uiHidden = true }

                      let idle = state false

                      let hidden =
                          { idle with
                              interaction =
                                  { idle.interaction with
                                      avatar = Some avatar } }

                      let actions = ResizeArray<ClientAction>()

                      let! stage =
                          if pmx then
                              view.RenderBackdrop(80, 24, avatar, actions.Add, palette) |> Task.FromResult
                          else
                              task {
                                  companion.PublishScenario(80, 24, avatar, hidden)
                                  let! stage = companion.RenderBackdropReadyAsync(80, 24, avatar, actions.Add, palette)
                                  return Option.get stage
                              }

                      let focus =
                          { new IFocusControl with
                              member _.FocusNext() = ()
                              member _.FocusPrevious() = ()
                              member _.FocusVertical _ = ()
                              member _.FocusHorizontal _ = ()
                              member _.Focus _ = () }

                      let bindings = Bindings(focus)
                      stage.Configure |> List.iter (fun configure -> configure bindings)

                      let handle (input: string) =
                          actions.Clear()
                          let decoder = InputDecoder()

                          let decoded =
                              decoder.Feed(System.Text.Encoding.UTF8.GetBytes(input).AsSpan())
                              @ decoder.Flush()

                          for event in decoded do
                              match event with
                              | KeyInput press -> bindings.TryFind press |> Option.iter (fun run -> run ())
                              | TextInput text -> Expect.isTrue (bindings.Text.Value text) "stage consumes text"
                              | Paste text -> Expect.isTrue (bindings.Paste.Value text) "stage consumes paste"
                              | _ -> failtestf "Unexpected input %A" event

                          List.ofSeq actions

                      for input in
                          [ "typing"
                            " "
                            "\u001b[32u"
                            "\r"
                            "\u0010"
                            "\u001bp"
                            "\u001b[200~mcMC\u001b[201~" ] do
                          Expect.isEmpty (handle input) "ordinary input does not dispatch composer actions"

                      let display =
                          if pmx then
                              StagePreferenceEdit.CyclePmxDisplay
                          else
                              StagePreferenceEdit.SetCompanionDisplay CellDisplay.Pixel

                      for input in [ "m"; "M"; "\u001b[109u"; "\u001b[109;2u" ] do
                          Expect.equal (handle input) [ ClientAction.EditStagePreferences display ] "display"

                      for input in [ "c"; "C"; "\u001b[99u"; "\u001b[99;2u" ] do
                          Expect.equal
                              (handle input)
                              [ ClientAction.EditStagePreferences StagePreferenceEdit.ToggleColor ]
                              "color"

                      for input in [ "r"; "R"; "\u001b[114u"; "\u001b[114;2u" ] do
                          Expect.equal
                              (handle input)
                              (if pmx then
                                   [ ClientAction.Avatar AvatarAction.ResetCamera ]
                               else
                                   [])
                              "PMX reset only"

                      Expect.equal
                          (handle "\t")
                          (if pmx then
                               [ ClientAction.Avatar AvatarAction.CycleComposition ]
                           else
                               [])
                          "PMX keeps Tab view"

                      if pmx then
                          let fallback =
                              TerminalClientView.render
                                  { columns = 80
                                    lines = 24
                                    palette = palette
                                    pulse = 0
                                    dispatch = actions.Add



                                    terminalLink = None
                                    nextCompanionDisplay = fun display -> display.Next
                                    nextCompanionCharacter = None
                                    renderAvatar = None }
                                  hidden

                          let bindings = Bindings(focus)
                          fallback.Configure |> List.iter (fun configure -> configure bindings)

                          let binding key =
                              bindings.TryFind(KeyChord.tryParse key |> Option.get)

                          for key, action in
                              [ "Left", AvatarAction.Orbit(-0.15f, 0.f)
                                "Right", AvatarAction.Orbit(0.15f, 0.f)
                                "Up", AvatarAction.Orbit(0.f, 0.10f)
                                "Down", AvatarAction.Orbit(0.f, -0.10f)
                                "+", AvatarAction.Zoom 1.f
                                "-", AvatarAction.Zoom -1.f ] do
                              actions.Clear()
                              (binding key).Value()

                              Expect.sequenceEqual
                                  actions
                                  [ ClientAction.Avatar action ]
                                  "camera key works without a backdrop"

                          Expect.isNone (binding "Shift+Left") "pan needs the rendered backdrop"
                  } ]

let private hintTests =
    testList
        "hidden UI hints"
        [ for pmx in [ false; true ] do
              testCase (
                  if pmx then
                      "3D retains camera hints"
                  else
                      "2D advertises poking without camera controls"
              )
              <| fun () ->
                  let snapshot = state false

                  let stage =
                      if pmx then
                          AvatarInteraction.create
                              { Model = "/tmp/test.pmx"
                                Display = (AvatarDisplay.Cell CellDisplay.Chars)
                                Color = StageColor.Color }
                      else
                          interaction

                  let snapshot =
                      { snapshot with
                          interaction =
                              { snapshot.interaction with
                                  avatar = Some { stage with uiHidden = true } } }

                  let actions = ResizeArray<ClientAction>()

                  let element =
                      TerminalClientView.render
                          { columns = 84
                            lines = 24
                            palette = palette
                            pulse = 0
                            dispatch = actions.Add



                            terminalLink = None
                            nextCompanionDisplay = fun display -> display.Next
                            nextCompanionCharacter = Some "claude"
                            renderAvatar = Some(fun _ _ _ -> Some(Ui.empty |> Ui.fill, None)) }
                          snapshot

                  let cells = draw 84 24 element
                  let text = String.concat "" [ for col in 0..83 -> cells[col, 23].Text ]
                  Expect.stringContains text "Esc show UI" "restore hint"
                  Expect.isFalse (text.Contains "Space pause") "manual pause is absent"
                  Expect.stringContains text "m display" "shared display"
                  Expect.stringContains text "c color" "both stages show the color shortcut"
                  Expect.equal (text.Contains "[Tab view]") pmx "PMX composition only"
                  Expect.equal (text.Contains "[Tab next]") (not pmx) "character selection belongs to 2D"
                  Expect.equal (text.Contains "[r reset]") pmx "PMX camera reset only"

                  let bounds =
                      { X = 0
                        Y = 0
                        Width = 84
                        Height = 24 }

                  let tree = UiLayout.arrange UiViewState.Empty "" element bounds bounds

                  let focus =
                      { new IFocusControl with
                          member _.FocusNext() = ()
                          member _.FocusPrevious() = ()
                          member _.FocusVertical _ = ()
                          member _.FocusHorizontal _ = ()
                          member _.Focus _ = () }

                  let restore = ClientAction.Avatar(AvatarAction.SetUiHidden false)

                  let display =
                      if pmx then
                          StagePreferenceEdit.CyclePmxDisplay
                      else
                          StagePreferenceEdit.SetCompanionDisplay CellDisplay.Pixel

                  for key, action in
                      [ yield "stage.restore", restore
                        yield "stage.display", ClientAction.EditStagePreferences display
                        yield "stage.color", ClientAction.EditStagePreferences StagePreferenceEdit.ToggleColor
                        if pmx then
                            yield "stage.view", ClientAction.Avatar AvatarAction.CycleComposition
                            yield "stage.reset", ClientAction.Avatar AvatarAction.ResetCamera
                        else
                            yield
                                "stage.next",
                                ClientAction.EditStagePreferences(StagePreferenceEdit.SetCompanionCharacter "claude") ] do
                      let node = UiLayout.tryFind (fun node -> node.Element.Key = key) tree |> Option.get
                      let hits = UiLayout.pathAt node.Bounds.X node.Bounds.Y tree |> Option.get
                      Expect.equal (List.last hits).Element.Key key "chip is the actual hit target"
                      let bindings = Bindings(focus, node.Bounds)
                      node.Element.Configure |> List.iter (fun configure -> configure bindings)
                      actions.Clear()

                      bindings.Click.Value
                          { Column = node.Bounds.X
                            Row = node.Bounds.Y
                            LocalColumn = 0
                            LocalRow = 0
                            Bounds = node.Bounds
                            Button = Left
                            Modifiers = Modifiers.None
                            ClickCount = 1 }

                      Expect.sequenceEqual actions [ action ] "each chip dispatches its own action"

                  let bindings = Bindings(focus)
                  element.Configure |> List.iter (fun configure -> configure bindings)

                  for chord, action in
                      [ "Esc", ClientAction.Escape
                        "Alt+V", ClientAction.Avatar AvatarAction.ToggleUiOverlay ] do
                      actions.Clear()
                      bindings.TryFind(KeyChord.tryParse chord |> Option.get).Value()
                      Expect.sequenceEqual actions [ action ] "restore key"
                      Expect.isFalse (act action snapshot).interaction.avatar.Value.uiHidden "restore leaves the stage"

          testCase "2D Tab stays bound in fallback and after the last chip is clipped"
          <| fun () ->
              let idle = state false

              let snapshot =
                  { idle with
                      interaction =
                          { idle.interaction with
                              avatar = Some { interaction with uiHidden = true } } }

              let actions = ResizeArray<ClientAction>()

              let next =
                  ClientAction.EditStagePreferences(StagePreferenceEdit.SetCompanionCharacter "claude")

              for width, backdrop, candidate, showNext in
                  [ 80, false, Some "claude", true
                    38, true, Some "claude", false
                    80, true, None, false
                    80, false, None, false ] do
                  let element =
                      TerminalClientView.render
                          { columns = width
                            lines = 24
                            palette = palette
                            terminalLink = None
                            pulse = 0
                            dispatch = actions.Add
                            nextCompanionDisplay = _.Next
                            nextCompanionCharacter = candidate
                            renderAvatar =
                              if backdrop then
                                  Some(fun _ _ _ -> Some(Ui.empty |> Ui.fill, None))
                              else
                                  None }
                          snapshot

                  let cells = draw width 24 element
                  let text = String.concat "" [ for col in 0 .. width - 1 -> cells[col, 23].Text ]
                  Expect.isTrue (text.Contains "[m display]" && text.Contains "[c color]") "earlier chips fit"
                  Expect.equal (text.Contains "[Tab next]") showNext "next chip follows the shared controls"

                  let decoder = InputDecoder()
                  let bindings = elementBindings element
                  actions.Clear()

                  for event in decoder.Feed([| 0x09uy |].AsSpan()) do
                      match event with
                      | KeyInput press -> bindings.TryFind press |> Option.iter (fun run -> run ())
                      | _ -> failtestf "Unexpected Tab event %A" event

                  Expect.sequenceEqual actions (candidate |> Option.map (fun _ -> next) |> Option.toList) "Tab action" ]

let private settingsTests =
    testList
        "config"
        [ testCase "client choices cycle sorted packs display and emotes and persist atomically"
          <| fun () ->
              use packs = new Packs()

              let mutable snapshot =
                  { state false with
                      companionPacks = [ "deepseek"; "claude" ] }

              let step field =
                  let pending, effects =
                      ClientTransition.update
                          0L
                          (ClientEvent.Act(ClientAction.StepSetting(PanelField.Companion field, 1)))
                          snapshot

                  let id, updated =
                      effects
                      |> List.pick (function
                          | ClientEffect.SavePreferences(id, preferences) -> Some(id, preferences)
                          | _ -> None)

                  ClientPreferences.save packs.Preferences updated |> ok

                  snapshot <-
                      ClientTransition.update 0L (ClientEvent.PreferencesSaved(id, Ok())) pending
                      |> fst

                  Expect.equal (ClientPreferences.load packs.Preferences |> ok) snapshot.preferences "persisted"

              for expected in
                  [ CompanionMode.Character "claude"
                    CompanionMode.Character "deepseek"
                    CompanionMode.Off
                    CompanionMode.Auto ] do
                  step CompanionSettingField.Character
                  Expect.equal snapshot.preferences.companion.Mode expected "sorted cycle"

              for expected in [ CellDisplay.Pixel; CellDisplay.Braille; CellDisplay.Chars ] do
                  step CompanionSettingField.Display
                  Expect.equal snapshot.preferences.companion.Display expected "display cycle"

              for expected in [ StageColor.Mono; StageColor.Color ] do
                  step CompanionSettingField.Color
                  Expect.equal snapshot.preferences.companion.Color expected "color cycle"

                  Expect.equal snapshot.preferences.companion.Display CellDisplay.Chars "color leaves geometry alone"

              step CompanionSettingField.Emotes
              Expect.isFalse snapshot.preferences.companion.Emotes "emotes off" ]


let tests =
    testList "client avatar controls/unit" [ hiddenInputTests; hintTests; settingsTests ]
