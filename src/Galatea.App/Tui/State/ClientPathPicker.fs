namespace Galatea.Tui

open System
open System.IO

module internal ClientPathPicker =
    let private update picker notice =
        ClientPanels.update (fun panel ->
            { panel with
                state = PanelState.PathPicker picker
                notice = notice })

    let private editor panel =
        ClientEditors.pageText panel PanelField.PathFilter ""

    let private request intent read picker (state: ClientSnapshot) =
        let id, next = ClientRequests.requestId state
        let text = state.panel |> Option.map editor |> Option.defaultValue ""

        update
            { picker with
                reading = Some(id, intent, text) }
            None
            next,
        [ ClientEffect.ReadPathPicker(id, read) ]

    let openSetting field (state: ClientSnapshot) =
        match state.panel, PathPickerTarget.tryCreate field, field with
        | Some { state = PanelState.Settings(settings, _, _) }, Some _, PanelField.Default _ when
            settings |> Option.forall (fun settings -> settings.version = "")
            ->
            ClientPanels.update
                (fun panel ->
                    { panel with
                        notice = Some "Load configuration before choosing a default path." })
                state,
            []
        | Some({ state = PanelState.Settings _ } as origin), Some target, _ ->
            let setting =
                match field with
                | PanelField.Session SettingField.Workdir -> Some((ClientState.conversation state).workdir, None)
                | PanelField.Default setting when not (ClientRequests.savingDefaults state) ->
                    Some(SettingFields.savedField setting origin.settings, None)
                | PanelField.Avatar setting when state.preferencesPending.IsNone ->
                    let avatar = state.preferences.avatar

                    let model =
                        if setting = AvatarSettingField.Model then
                            None
                        else
                            avatar |> Option.map _.Model

                    Some(AvatarSettingFields.rawValue setting avatar, model)
                | _ -> None

            match setting with
            | Some(current, model) ->
                let picker =
                    { target = target
                      settingsVersion = origin.settings |> Option.map _.version |> Option.defaultValue ""
                      root = None
                      back = []
                      forward = []
                      expanded = Map.empty
                      reading = None
                      showHidden = false
                      showAllFiles = false }

                let originKey =
                    { panel = origin.name
                      slot = PanelListSlot.SettingsFields }

                let next =
                    state
                    |> ClientPanelUpdate.update PanelOwner.Active (PanelAction.SelectList(originKey, field.key))
                    |> ClientPanels.openPanel (PanelState.PathPicker picker)

                let read =
                    PathPickerRead.Start(target.kind, current, model, (ClientState.conversation state).workdir)

                request (PathTravel.Open None) read picker next
            | None -> state, []
        | _ -> state, []

    let private apply (picker: PathPickerState) value state =
        let next, effects = ClientState.closePanel state

        let next, save =
            ClientSettingsActions.applyPickedPath picker.target.field picker.settingsVersion value next

        next, effects @ save

    let private openDirectory intent path picker =
        request intent (PathPickerRead.List path) picker

    let private select path state =
        ClientPanelUpdate.update PanelOwner.Active (PanelAction.SelectList(PathPicker.listKey, path)) state

    let act action (state: ClientSnapshot) =
        match state.panel with
        | Some({ state = PanelState.PathPicker picker } as panel) ->
            let entry path =
                PathPicker.rows (editor panel) picker
                |> List.tryFind (fun row -> row.entry.path = path)

            let unchanged = state, []

            match action with
            | PathPickerAction.ToggleHidden ->
                update
                    { picker with
                        showHidden = not picker.showHidden }
                    panel.notice
                    state,
                []
            | PathPickerAction.ToggleAllFiles when picker.target.kind <> PathPickerKind.Folder ->
                update
                    { picker with
                        showAllFiles = not picker.showAllFiles }
                    panel.notice
                    state,
                []
            | PathPickerAction.Clear when picker.target.clearable -> apply picker "" state
            | PathPickerAction.Authored when PathPicker.motion picker.target.field -> apply picker "authored" state
            | PathPickerAction.Home -> request (PathTravel.Open None) PathPickerRead.Home picker state
            | PathPickerAction.SubmitInput ->
                let input = (editor panel).Trim()

                if PathPicker.isPath input then
                    request (PathTravel.Open None) (PathPickerRead.Resolve(input, picker.target.kind)) picker state
                else
                    unchanged
            | PathPickerAction.Back ->
                match picker.back with
                | location :: _ -> openDirectory PathTravel.Back location.directory picker state
                | [] -> unchanged
            | PathPickerAction.Forward ->
                match picker.forward with
                | location :: _ -> openDirectory PathTravel.Forward location.directory picker state
                | [] -> unchanged
            | PathPickerAction.Parent ->
                match picker.root with
                | Some root ->
                    match Path.GetDirectoryName root.directory |> Option.ofObj with
                    | Some parent -> openDirectory (PathTravel.Open(Some root.directory)) parent picker state
                    | None -> unchanged
                | None -> unchanged
            | _ when picker.reading.IsSome -> unchanged
            | PathPickerAction.SelectFolder when picker.target.kind = PathPickerKind.Folder ->
                match picker.root with
                | Some root -> request (PathTravel.Open None) (PathPickerRead.ChooseFolder root.directory) picker state
                | None -> unchanged
            | PathPickerAction.Activate path ->
                match entry path with
                | Some { entry = { kind = PathEntryKind.File } } when
                    PathPickerTarget.matchesFile picker.target.kind path
                    ->
                    request (PathTravel.Open None) (PathPickerRead.Resolve(path, picker.target.kind)) picker state
                | Some { entry = { kind = PathEntryKind.File } } ->
                    let message =
                        match picker.target.kind with
                        | PathPickerKind.File extensions ->
                            "Choose a file ending in " + String.concat " or " extensions + "."
                        | PathPickerKind.Folder ->
                            "Files are previews. Use Select this folder to confirm the open folder."

                    update picker (Some message) state, []
                | Some _ -> openDirectory (PathTravel.Open None) path picker state
                | None -> unchanged
            | PathPickerAction.Expand path ->
                match entry path with
                | Some { entry = { kind = PathEntryKind.Directory }
                         expanded = false } ->
                    if picker.expanded.Count >= 12 then
                        update picker (Some "Collapse a branch before expanding another folder.") state, []
                    else
                        openDirectory (PathTravel.Expand path) path picker state
                | _ -> unchanged
            | PathPickerAction.Collapse path ->
                let rec remove directory (expanded: Map<string, PathListing>) =
                    match expanded.TryFind directory with
                    | None -> expanded
                    | Some listing ->
                        (expanded.Remove directory, listing.entries)
                        ||> List.fold (fun remaining entry -> remove entry.path remaining)

                if picker.expanded.ContainsKey path then
                    update
                        { picker with
                            expanded = remove path picker.expanded }
                        None
                        state
                    |> select path,
                    []
                else
                    unchanged
            | _ -> unchanged
        | _ -> state, []

    let private acceptDirectory intent input listing highlighted picker (panel: ClientPanel) =
        match intent with
        | PathTravel.Expand directory ->
            { panel with
                state =
                    PanelState.PathPicker
                        { picker with
                            expanded = picker.expanded.Add(directory, listing) }
                notice = None }
        | _ ->
            let prior =
                picker.root
                |> Option.map (fun root ->
                    { directory = root.directory
                      highlighted = panel.listSelections.TryFind PathPicker.listKey })

            let push history =
                (Option.toList prior @ history) |> List.truncate 64

            let back, forward, focus =
                match intent, picker.back, picker.forward with
                | PathTravel.Back, previous :: rest, _ -> rest, push picker.forward, previous.highlighted
                | PathTravel.Forward, _, next :: rest -> push picker.back, rest, next.highlighted
                | PathTravel.Open focus, _, _ ->
                    let highlight = Option.orElse highlighted focus

                    if prior |> Option.exists (fun location -> location.directory <> listing.directory) then
                        push picker.back, [], highlight
                    else
                        picker.back, picker.forward, highlight
                | _ -> picker.back, picker.forward, None

            let showHidden =
                picker.showHidden
                || (listing.entries
                    |> List.exists (fun entry -> Some entry.path = focus && entry.hidden))

            { panel with
                state =
                    PanelState.PathPicker
                        { picker with
                            root = Some listing
                            back = back
                            forward = forward
                            expanded = Map.empty
                            showHidden = showHidden }
                editors =
                    if editor panel = input then
                        panel.editors.Remove PanelField.PathFilter
                    else
                        panel.editors
                listSelections =
                    match focus with
                    | Some path -> panel.listSelections.Add(PathPicker.listKey, path)
                    | None -> panel.listSelections.Remove PathPicker.listKey
                notice = None }

    let received id result (state: ClientSnapshot) =
        let waiting (panel: ClientPanel) =
            match panel.state with
            | PanelState.PathPicker({ reading = Some(expected, intent, input) } as picker) when id = expected ->
                Some({ picker with reading = None }, intent, input)
            | _ -> None

        match result, state.panel |> Option.bind waiting with
        | Ok(PathPickerReadResult.Selected path), Some(picker, _, _) -> apply picker path state
        | _ ->
            let accept panel =
                match waiting panel with
                | None -> panel
                | Some(picker, intent, input) ->
                    match result with
                    | Ok(PathPickerReadResult.Directory(listing, highlighted)) ->
                        acceptDirectory intent input listing highlighted picker panel
                    | Error problem ->
                        { panel with
                            state = PanelState.PathPicker picker
                            notice = Some problem }
                    | Ok(PathPickerReadResult.Selected _) ->
                        { panel with
                            state = PanelState.PathPicker picker
                            notice = Some "Choose the path again to apply it." }

            ClientPanels.map accept state, []
