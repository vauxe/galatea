namespace Galatea.Tui

open Galatea.Terminal

module internal Rewind =
    let view (context: PanelRenderContext<RewindMsg>) (state: ClientSnapshot) (local: RewindState) =
        let dispatch = context.dispatch
        let pending = ClientState.pendingRewind state
        let busy = ClientState.rewindBusy state

        let candidates =
            match pending with
            | Some(_, draft) -> [ draft.input, draft.text ]
            | None -> ClientState.rewindPrompts state |> List.map (fun (id, item) -> id, item.text)

        let selected = RewindState.resolve candidates local |> Option.map fst
        let compact = context.width < 64

        let summary =
            if pending.IsSome then
                if compact then "Confirm" else "Confirm pending rewind"
            elif busy then
                if compact then "Preparing" else "Preparing…"
            else
                match candidates |> List.tryFindIndex (fun (input, _) -> Some input = selected) with
                | Some index ->
                    match candidates.Length - index - 1 with
                    | 1 when compact -> "1 turn"
                    | count when compact -> $"{count} turns"
                    | 1 -> "1 subsequent turn"
                    | count -> $"{count} subsequent turns"
                | None -> ""

        let prompts =
            if candidates.IsEmpty then
                PanelWidgets.note context.palette "No prompts to rewind."
                |> Ui.focusable
                |> Ui.key (context.scope.key "prompts")
                |> Ui.bind TerminalKeys.configureControl
            else
                let rows =
                    candidates
                    |> List.mapi (fun index (input, text) ->
                        input,
                        $"{index + 1}. {ClientChrome.singleLine text}",
                        fun () -> dispatch (RewindMsg.Confirm input))

                PanelWidgets.list
                    context.scope
                    "prompts"
                    (max 1 context.height)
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
            header = PanelHeader.Title("Rewind", summary)
            body = [ prompts ]
            pinnedActions = []
            readers = Map.empty
            hint =
                if pending.IsSome then "Enter rewind"
                elif busy || selected.IsNone then ""
                elif compact then "↑↓ · Enter · f fork"
                else "↑↓ prompt · Enter rewind · f fork"
            bindShortcuts =
                fun bindings ->
                    if not busy then
                        for input in Option.toList selected do
                            bindings.Bind("F", fun () -> dispatch (RewindMsg.Fork input))
        }
