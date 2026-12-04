namespace Galatea.Tui

open Galatea.Terminal

module internal Rewind =
    let view (context: PanelRenderContext<RewindMsg>) (state: ClientSnapshot) (local: RewindState) =
        let dispatch = context.dispatch
        let cursor = (ClientState.conversation state).cursor
        let pending = ClientState.pendingRewind state
        let busy = ClientState.rewindBusy state

        let candidates =
            match pending with
            | Some(_, draft) -> [ draft.input, draft.text ]
            | None -> ClientState.rewindPrompts state |> List.map (fun (id, item) -> id, item.text)

        let selected = RewindState.resolve candidates local |> Option.map fst

        let laterTurns =
            candidates
            |> List.tryFindIndex (fun (input, _) -> Some input = selected)
            |> Option.map (fun index -> candidates.Length - index - 1)
            |> Option.defaultValue 0

        let headline =
            if pending.IsSome then
                "Confirm pending rewind"
            else
                sprintf "Rewind · %d subsequent turn(s)" laterTurns

        let description =
            if pending.IsSome then
                "Enter confirms the pending request"
            elif busy then
                "Preparing rewind…"
            elif candidates.IsEmpty then
                "Load earlier prompts to rewind"
            else
                "Restore a prior prompt to the composer"

        let note value =
            Ui.spans Wrap [ [ TerminalTheme.secondary context.palette value ] ]

        let button key label message =
            PanelWidgets.button context.scope key label (fun () -> dispatch message)

        let prompts =
            if candidates.IsEmpty then
                note "No matching items."
                |> Ui.focusable
                |> Ui.key (context.scope.key "prompts")
                |> Ui.bind TerminalKeys.configureControl
            else
                let rows =
                    candidates
                    |> List.map (fun (input, text) ->
                        let marker = if Some input = selected then "◉ " else "○ "
                        input, marker + text.Replace("\n", " "), fun () -> dispatch (RewindMsg.Confirm input))

                PanelWidgets.list
                    context.scope
                    "prompts"
                    (max 1 (min 10 (context.height - 6)))
                    selected
                    (RewindMsg.Select >> dispatch)
                    rows
                |> Ui.bind (fun bindings ->
                    for alias, original in [ Key.Left, Key.Up; Key.Right, Key.Down ] do
                        bindings.TryFind(KeyPress.Of original)
                        |> Option.iter (fun action -> TerminalKeys.bindPress bindings (KeyPress.Of alias) action)

                    if not busy then
                        bindings.Bind(
                            "F",
                            fun () ->
                                bindings.SelectedListIndex()
                                |> Option.bind (fun index -> List.tryItem index candidates)
                                |> Option.iter (fst >> RewindMsg.Fork >> dispatch)
                        ))

        {
            surface = RewindState.surface
            header = PanelHeader.Title("Rewind prompt", "")
            body =
                [
                    if context.height <= 11 then
                        yield Ui.text headline
                        yield note description
                    else
                        yield PanelWidgets.blastRadiusBanner context.palette headline description
                        yield PanelWidgets.sectionHeader context.palette context.width "Select a prompt"
                    yield prompts
                ]
            pinnedActions =
                [
                    if not busy && (selected.IsSome || cursor.IsSome) then
                        yield
                            Ui.flow
                                [
                                    for input in Option.toList selected do
                                        yield button "fork" "Fork" (RewindMsg.Fork input)
                                    for value in Option.toList cursor do
                                        yield button "older" "Older" (RewindMsg.Older value)
                                ]
                ]
            readers = Map.empty
            hint =
                if busy && pending.IsNone then
                    "Preparing…"
                elif busy then
                    "Enter rewind"
                else
                    "↑↓ prompt · Enter rewind · f fork"
                    + (if cursor.IsSome then " · l older" else "")
            bindShortcuts =
                fun bindings ->
                    if not busy then
                        for input in Option.toList selected do
                            bindings.Bind("F", fun () -> dispatch (RewindMsg.Fork input))

                        for value in Option.toList cursor do
                            bindings.Bind("L", fun () -> dispatch (RewindMsg.Older value))
        }
