namespace Galatea.Tui

open System
open Galatea.Protocol

module internal ClientSettingsActions =
    open ClientConversations
    open ClientRequests
    open ClientState

    let private cycleChoice (choices: string list) (currentVal: string) (delta: int) =
        if choices.IsEmpty then
            None
        else
            let ring =
                if List.contains currentVal choices then
                    choices
                else
                    currentVal :: choices

            let idx = List.findIndex ((=) currentVal) ring
            let nextIdx = (idx + delta + ring.Length) % ring.Length
            Some ring[nextIdx]

    let private reportValidation operation reason state = validationFailed operation reason state

    let private setBinding workdir model effort (state: ClientSnapshot) =
        let state = resolveLocal ClientOperation.Binding state

        let view = conversation state

        if view.session.IsNone then
            let directoryChanged = workdir |> Option.exists ((<>) view.workdir)

            let choose (current: BindingChoice) selection =
                let current =
                    if directoryChanged then
                        current.withDefault None
                    else
                        current

                current.choose selection

            let summary =
                match workdir, model, effort with
                | _, Some m, Some e -> Some(sprintf "Model: %s · effort: %s." m e)
                | _, Some m, None -> Some(sprintf "Session model: %s." m)
                | _, None, Some e -> Some(sprintf "Reasoning effort: %s." e)
                | Some w, None, None -> Some(sprintf "Working directory: %s." w)
                | None, None, None -> None

            let next =
                change
                    state.selected
                    (fun v ->
                        { v with
                            workdir = defaultArg workdir v.workdir
                            modelChoice = choose v.modelChoice model
                            effortChoice = choose v.effortChoice effort })
                    state

            let next =
                match summary with
                | Some msg ->
                    { next with
                        feedback = ClientFeedback.progress msg next.feedback }
                | None -> next

            if directoryChanged then
                queryConfiguration next
            else
                next, []
        else if workdir.IsNone && model.IsNone && effort.IsNone then
            state, []
        else
            let change =
                { BindingRequest.empty with
                    workdir = workdir
                    model = model
                    reasoning_effort = effort |> Option.map Some }

            sendControl (fun session -> ControlRequest.Bind(session, change)) state

    let actSetBinding workdir model effort state =
        if workdir |> Option.exists String.IsNullOrWhiteSpace then
            reportValidation ClientOperation.Binding "Enter a working directory." state
        else
            setBinding workdir model effort state

    let private actClearEffort (state: ClientSnapshot) =
        let state = resolveLocal ClientOperation.Binding state

        if (conversation state).session.IsNone then
            let next =
                change
                    state.selected
                    (fun v ->
                        { v with
                            effortChoice = BindingChoice.Inherited((draft state v.workdir).effort) })
                    state

            let next =
                { next with
                    feedback = ClientFeedback.progress "Reasoning effort: default." next.feedback }

            queryConfiguration next
        else
            sendControl
                (fun session ->
                    ControlRequest.Bind(
                        session,
                        { BindingRequest.empty with
                            reasoning_effort = Some None }
                    ))
                state

    let private applyDefault context version field value state =
        let operation = ClientOperation.Settings SettingsOperation.SetDefaults

        if savingDefaults state then
            state, []
        elif version = "" then
            reportValidation operation "Load configuration before editing defaults." state
        else
            match SettingFields.defaultEdit field value with
            | Ok edit -> querySettings context (SettingsRequest.SetDefaults(version, [ edit ])) state
            | Error reason -> reportValidation operation reason state

    let private submitBudget (value: string) state =
        match Int64.TryParse value with
        | true, value when value >= 0L -> sendControl (fun session -> ControlRequest.Budget(session, value)) state
        | _ -> reportValidation ClientOperation.Budget "Enter a nonnegative integer total token budget." state

    let actSubmitBudget state =
        let fallback =
            selectedSession state
            |> Option.bind _.budget_limit
            |> Option.map string<int64>
            |> Option.defaultValue ""

        submitBudget (panelText PanelField.TokenBudget fallback state) state

    let private actApplySessionField field (value: string) state =
        match field with
        | SettingField.Model when not (String.IsNullOrWhiteSpace value) ->
            actSetBinding None (Some(value.Trim())) None state
        | SettingField.Workdir -> actSetBinding (Some value) None None state
        | SettingField.ReasoningEffort when String.IsNullOrWhiteSpace value -> actClearEffort state
        | SettingField.ReasoningEffort -> actSetBinding None None (Some(value.Trim())) state
        | SettingField.Tools ->
            let values =
                value.Split([| '\n'; ',' |], StringSplitOptions.RemoveEmptyEntries)
                |> Array.map _.Trim()
                |> Array.filter ((<>) "")
                |> Array.toList

            sendControl
                (fun session ->
                    ControlRequest.Bind(
                        session,
                        { BindingRequest.empty with
                            tools = Some values }
                    ))
                state
        | _ -> state, []

    let actSubmitInline (state: ClientSnapshot) =
        let clear =
            ClientPanelUpdate.update PanelOwner.Active PanelAction.ClearSelectedField

        match state.panel with
        | Some({ state = PanelState.Settings(settings, Some(field, baseVersion), refused) } as panel) ->
            let editor = panel.editors[field]
            let value = editor.Text

            match field with
            | PanelField.Session SettingField.Workdir when String.IsNullOrWhiteSpace value ->
                actSetBinding (Some value) None None state
            | PanelField.Session setting ->
                let next, effects = actApplySessionField setting value state
                clear next, effects
            | PanelField.TokenBudget ->
                let next, effects = submitBudget value state
                (if effects.IsEmpty then next else clear next), effects
            | PanelField.Default _ when savingDefaults state -> state, []
            | PanelField.Default setting ->
                let currentVersion = settings |> Option.map _.version |> Option.defaultValue ""
                let version = if refused then currentVersion else baseVersion

                if
                    version <> ""
                    && version = currentVersion
                    && value = SettingFields.savedField setting settings
                then
                    clear state, []
                else
                    let next, effects =
                        applyDefault
                            (RequestContext.InlineDefaultSave(field, editor.Version))
                            version
                            setting
                            value
                            state

                    if refused && not effects.IsEmpty then
                        ClientPanels.update
                            (fun panel ->
                                { panel with
                                    state = PanelState.Settings(settings, Some(field, version), false) })
                            next,
                        effects
                    else
                        next, effects
            | _ -> state, []
        | _ -> state, []

    let actStepSetting field delta (state: ClientSnapshot) =
        let settings = state.panel |> Option.bind _.settings
        let choices = SettingFields.choices settings field

        match field with
        | PanelField.Session name ->
            let view = conversation state

            let current =
                match name with
                | SettingField.Model -> defaultArg view.model ""
                | SettingField.ReasoningEffort -> defaultArg view.effort ""
                | _ -> ""

            match cycleChoice choices current delta with
            | Some value when value <> current && (name <> SettingField.Model || value <> "") ->
                actApplySessionField name value state
            | _ -> state, []
        | PanelField.Default name ->
            let current = SettingFields.savedField name settings

            match cycleChoice choices current delta with
            | Some value when value <> current ->
                let version = settings |> Option.map _.version |> Option.defaultValue ""
                applyDefault RequestContext.Default version name value state
            | _ -> state, []
        | _ -> state, []

    let actSubmitToolsBinding (state: ClientSnapshot) =
        match selectedSession state with
        | Some session when session.state <> SessionRunState.Closed ->
            let tools =
                panelText (PanelField.Session SettingField.Tools) (String.concat ", " session.binding.tools) state

            actApplySessionField SettingField.Tools tools state
        | _ -> state, []

    let actToggleTool tool (state: ClientSnapshot) =
        match selectedSession state with
        | Some session when session.state <> SessionRunState.Closed ->
            let tools =
                if List.contains tool session.binding.tools then
                    session.binding.tools |> List.filter ((<>) tool)
                else
                    session.binding.tools @ [ tool ]

            let next =
                ClientEditors.setPanelText
                    state.selected
                    (PanelField.Session SettingField.Tools)
                    (String.concat ", " tools)
                    state

            sendControl
                (fun session ->
                    ControlRequest.Bind(
                        session,
                        { BindingRequest.empty with
                            tools = Some tools }
                    ))
                next
        | _ -> state, []
