namespace Galatea.Tui

open Galatea.Protocol
open Galatea.Terminal

open PanelControls

module internal DetailPanels =
    let private action frame value =
        renderDispatch frame (ClientAction.Detail value)

    let private button frame key label callback =
        renderButton frame (PanelButton.Detail key) label callback

    let private command frame key label value =
        button frame key label (fun () -> action frame value)

    let private cancel frame =
        button frame "cancel" "Cancel" (renderClose frame)

    let private fieldView frame (field: DetailField) =
        let key = PanelField.Detail field.key
        let value = DetailForms.read frame.panel field.key

        match field.input with
        | DetailInput.Text -> renderPanelEntry frame field.label key value None
        | DetailInput.Multiline -> renderMultilineEditor frame field.label key value
        | DetailInput.Path ->
            Ui.vertical
                [ renderPanelEntry frame field.label key value None
                  button frame ("browse-" + field.key) ("Browse " + field.label) (fun () ->
                      renderDispatch frame (ClientAction.BrowseSetting key)) ]
        | DetailInput.Choices choices ->
            let selected =
                choices |> List.tryFindIndex (fst >> (=) value) |> Option.defaultValue 0

            let _, label = choices[selected]

            button frame field.key (field.label + " · " + label) (fun () ->
                let next, _ = choices[(selected + 1) % choices.Length]
                renderChangePage frame (PanelAction.SetFieldText(key, next)))

    let private form frame fields actions =
        [ yield!
              fields
              |> List.filter (DetailForms.visible (DetailForms.read frame.panel))
              |> List.map (fieldView frame)
          yield buttons ([ command frame "save" "Save" DetailAction.Save; cancel frame ] @ actions) ]

    let private listKey frame =
        { panel = frame.panel.name
          slot = PanelListSlot.Main }

    let private collection frame kind config =
        let openForm detail () = action frame (DetailAction.Open detail)
        let key = listKey frame

        let add, rows =
            match kind with
            | SettingsCollection.Providers ->
                SettingsDetail.Provider None,
                [ for KeyValue(name, provider) in DetailForms.providers config do
                      (name, name + " · " + provider.kind, openForm (SettingsDetail.Provider(Some name))),
                      [ command frame "delete" "Delete" (DetailAction.RemoveProvider name) ] ]
            | SettingsCollection.Mcp ->
                SettingsDetail.Mount None,
                [ for index, mount in DetailForms.mounts config |> List.indexed do
                      let transport = if mount.url.IsSome then "HTTP" else "Stdio"

                      (string<int> index, mount.prefix + " · " + transport, openForm (SettingsDetail.Mount(Some index))),
                      [ command frame "delete" "Delete" (DetailAction.RemoveMount index) ] ]
            | SettingsCollection.Hooks group ->
                let hooks = DetailForms.hookList group config

                SettingsDetail.Hook(group, None),
                [ for index, hook in List.indexed hooks do
                      (string<int> index, hook.command, openForm (SettingsDetail.Hook(group, Some index))),
                      [ if index > 0 then
                            command frame "up" "Move up" (DetailAction.MoveHook(group, index, -1))
                        if index < hooks.Length - 1 then
                            command frame "down" "Move down" (DetailAction.MoveHook(group, index, 1))
                        command frame "delete" "Delete" (DetailAction.RemoveHook(group, index)) ] ]

        let selected =
            frame.panel.listSelections.TryFind key
            |> Option.bind (fun id -> List.tryFind (fun ((key, _, _), _) -> key = id) rows)
            |> Option.orElseWith (fun () -> List.tryHead rows)

        [ yield renderList frame (List.map fst rows)
          yield
              buttons (
                  command frame "add" "Add" (DetailAction.Open add)
                  :: (selected |> Option.map snd |> Option.defaultValue [])
              ) ]

    let settings (frame: PanelRenderFrame) detail (settings: SettingsSnapshot option) =
        let view = ClientState.conversation frame.state

        match detail with
        | SettingsDetail.Collection kind ->
            [ for snapshot in Option.toList settings do
                  if kind = SettingsCollection.Mcp && snapshot.restart_required then
                      yield renderBlastRadiusBanner frame "Restart the host to apply MCP changes." ""

                  yield! collection frame kind snapshot.config ]
        | SettingsDetail.SessionProfile names ->
            [ let select name =
                  fun () -> action frame (DetailAction.SetSessionProfile name)

              yield
                  renderList
                      frame
                      [ "", "None", select None
                        for name in names do
                            name,
                            (if view.setup.profile = Some name then
                                 name + " · ✓"
                             else
                                 name),
                            select (Some name) ] ]
        | _ ->
            let actions =
                match detail with
                | SettingsDetail.Model _ -> [ command frame "clear" "Clear model" DetailAction.ClearModel ]
                | _ -> []

            form frame (DetailForms.settingsFields detail settings view.setup) actions

    let profiles frame names =
        [ yield
              renderList
                  frame
                  [ for name in names do
                        name, name, fun () -> action frame (DetailAction.OpenProfile name) ]
          yield command frame "new" "New profile" DetailAction.NewProfile ]

    let profile frame detail =
        match detail with
        | ProfileDetail.Loading _ -> []
        | ProfileDetail.ConfirmDelete name ->
            [ mutedNote frame ("Delete profile " + name + "?")
              buttons
                  [ command frame "confirm-delete" "Delete profile" DetailAction.DeleteProfile
                    button frame "cancel-delete" "Cancel" (fun () -> renderDispatch frame ClientAction.Escape) ] ]
        | (ProfileDetail.New | ProfileDetail.Edit _) ->
            let isNew = detail = ProfileDetail.New

            let fields =
                DetailForms.profileFields None
                |> List.filter (fun field -> isNew || field.key <> "name")

            let actions =
                [ if not isNew then
                      command frame "start" "Start Session" (DetailAction.StartProfile false)
                      command frame "start-directory" "Choose directory…" (DetailAction.StartProfile true)
                      command frame "delete" "Delete" DetailAction.ConfirmProfileDelete ]

            form frame fields actions
