namespace Galatea.Tui

open Galatea.Terminal

open PanelControls

module internal ReferencePanel =
    let view (frame: PanelRenderFrame) =
        let state = frame.state
        let panel = frame.panel
        let dispatch = renderDispatch frame
        let changePage = renderChangePage frame

        let candidates = ClientComposer.referenceCandidates state
        let selected = ClientComposer.referenceSelected state

        let keys action =
            ClientKeys.keysFor action |> String.concat "/"

        let action = if candidates.IsEmpty then " refresh" else " insert"

        [ yield
              (text (
                  "Paths · "
                  + keys KeyActionId.ComposerSend
                  + action
                  + " · "
                  + keys KeyActionId.PanelDismiss
                  + " close"
              ))

          if panel.referenceSearch |> Option.exists (fun search -> search.paths.IsNone) then
              yield (text "Searching paths…")
          elif candidates.IsEmpty then
              yield (text "No matching paths")

          yield
              (Ui.listBox
                  { Items = candidates
                    ValueColumns = []
                    SectionHeaders = Set.empty
                    Dividers = Set.empty
                    ActivateOnClick = true
                    ActiveWhenUnfocused = true
                    ViewKey = Some(panel.listViewKey PanelListSlot.Completion)
                    Selected =
                      candidates
                      |> List.tryFindIndex (fun path -> Some path = selected)
                      |> Option.defaultValue 0
                    OnFocus =
                      fun index ->
                          candidates
                          |> List.tryItem index
                          |> Option.iter (fun path ->
                              changePage (
                                  PanelAction.SelectList(
                                      { panel = PanelKind.Reference
                                        slot = PanelListSlot.Completion },
                                      path
                                  )
                              ))
                    OnActivate =
                      fun index ->
                          candidates
                          |> List.tryItem index
                          |> Option.iter (fun path -> dispatch (ClientAction.CompleteReference path)) }
               |> Ui.key (PanelControlKey.list PanelKind.Reference PanelListSlot.Completion)
               |> Ui.fixedHeight (max 1 (min 6 candidates.Length)))

          for notice in Option.toList panel.notice do
              yield (Ui.wrapped notice) ]
