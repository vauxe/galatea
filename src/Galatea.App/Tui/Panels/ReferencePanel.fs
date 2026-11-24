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
        let channel = state.activeChannel.IsSome

        let rows =
            if channel then
                let members = ClientComposer.referenceMembers state

                let paths =
                    ClientComposer.referencePaths state
                    |> List.filter (fun path -> not (List.contains path members))

                [ if not members.IsEmpty then
                      yield ("Members", None)

                      for handle in members do
                          yield "@" + handle, Some handle
                  if not paths.IsEmpty then
                      yield ("Paths", None)

                      for path in paths do
                          yield path, Some path ]
            else
                candidates |> List.map (fun path -> path, Some path)

        let token index =
            rows |> List.tryItem index |> Option.bind snd

        let keys action =
            ClientKeys.keysFor action |> String.concat "/"

        let action = if candidates.IsEmpty then " refresh" else " insert"

        [ yield
              (text (
                  (if channel then "References · " else "Paths · ")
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
                  { Items = List.map fst rows
                    ValueColumns = []
                    SectionHeaders =
                      rows
                      |> List.indexed
                      |> List.choose (fun (i, (_, token)) -> if token.IsNone then Some i else None)
                      |> Set.ofList
                    Dividers = Set.empty
                    ActivateOnClick = true
                    ActiveWhenUnfocused = true
                    ViewKey = Some(panel.listViewKey PanelListSlot.Completion)
                    Selected =
                      rows
                      |> List.tryFindIndex (fun (_, token) -> token.IsSome && token = selected)
                      |> Option.defaultValue 0
                    OnFocus =
                      fun index ->
                          token index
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
                          token index
                          |> Option.iter (fun path -> dispatch (ClientAction.CompleteReference path)) }
               |> Ui.key (PanelControlKey.list PanelKind.Reference PanelListSlot.Completion)
               |> Ui.fixedHeight (max 1 (min (if channel then 8 else 6) rows.Length)))

          for notice in Option.toList panel.notice do
              yield (Ui.wrapped notice) ]
