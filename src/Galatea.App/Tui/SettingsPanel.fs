namespace Galatea.Tui

open System
open Galatea.Terminal
open Galatea.Protocol

open PanelControls

module internal SettingsPanel =
    let private providerPresets =
        [ "stub"
          "openai-responses"
          "openai-chat"
          "openai-chatgpt"
          "anthropic"
          "deepseek-chat"
          "deepseek-responses" ]

    let private builtInBaseUrls =
        Set.ofList
            [ "https://api.openai.com/v1"
              "https://api.anthropic.com/v1"
              "https://api.deepseek.com" ]

    let private builtInKeyEnvs =
        Set.ofList [ "OPENAI_API_KEY"; "ANTHROPIC_API_KEY"; "DEEPSEEK_API_KEY" ]

    let private defaultKeyEnvFor =
        function
        | "openai-responses"
        | "openai-chat" -> Some "OPENAI_API_KEY"
        | "anthropic" -> Some "ANTHROPIC_API_KEY"
        | "deepseek-chat"
        | "deepseek-responses" -> Some "DEEPSEEK_API_KEY"
        | _ -> None

    let private defaultModelFor =
        function
        | "stub" -> "stub"
        | "anthropic" -> "claude-sonnet-4-6"
        | "deepseek-chat"
        | "deepseek-responses" -> "deepseek-chat"
        | _ -> "gpt-5.4"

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

    let private rowDescription (hasSession: bool) (rowId: string) =
        match rowId with
        | "session:model" -> "Active model for this Session; takes effect on the next turn."
        | "session:reasoning_effort" -> "Thinking depth for this Session (default uses the model standard)."
        | "session:workdir" ->
            if hasSession then
                "Workspace directory bound to this Session."
            else
                "Workspace directory bound when starting this conversation."
        | "session:tools" -> "Explicit tool allowlist for this Session (comma or newline separated)."
        | "session:budget" -> "Maximum total tokens shared by this root Session and its subagents."
        | "default:kind" -> "Default provider protocol saved to config.json (restart backend to apply)."
        | "default:model" -> "Default model for new Sessions in config.json (restart backend to apply)."
        | "default:reasoning_effort" -> "Default thinking depth in config.json (restart backend to apply)."
        | "default:key_env" -> "Environment variable name holding your API key (e.g. OPENAI_API_KEY)."
        | "default:auth_file" -> "Absolute path to OAuth token file (used by openai-chatgpt only)."
        | "default:base_url" -> "HTTPS API endpoint in config.json (leave blank for provider default)."
        | "default:context_window" ->
            "Model context window in tokens; automatic compaction runs when a request plus max tokens reaches it."
        | "default:max_tokens" -> "Max output tokens per model reply (must stay below context window)."
        | "default:local.root" -> "Optional host directory confining local file tools and instructions."
        | _ -> "Select a row to edit or use Left/Right to switch options immediately."

    let view (frame: PanelRenderFrame) =
        let currentState = frame.actions.current

        let fieldText =
            fun field fallback -> ClientEditors.panelText frame.actions.target field fallback (currentState ())

        let state = frame.state
        let panel = frame.panel
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let invoke callback value = renderInvoke frame callback value
        let change = renderChange frame
        let view = ClientState.conversation state
        let panelState = ClientState.panelState state

        let settings = panel.data |> Option.bind ClientPanelData.settings
        let settingsVersion = settings |> Option.map _.version |> Option.defaultValue ""
        let defaultsDraft = panelState.settings.defaultsDraft
        let savingDefaults = ClientRequests.savingDefaults state
        let editingBudget = panelState.settings.editingSessionBudget
        let settingsScope = panelState.settings.scope
        let selectedField = panelState.settings.ActiveField

        let liveDraft = renderLiveDraft frame
        let draftFor = renderDraftFor frame
        let editDefault = renderEditDefault frame
        let button = renderButton frame
        let listNamed = renderListNamed frame
        let control = renderControl frame
        let settingsChoices = renderSettingsChoices frame

        rows.Add(renderInspectorTabs frame)

        if panel.notice.IsNone && (settings |> Option.exists _.restart_required) then
            rows.Add(renderBlastRadiusBanner frame "Restart required" "Saved config.json differs from running backend.")

        rows.Add(renderFilterRow frame PanelField.SettingsFilter)

        let stepL, stepR = "◂ ", " ▸"
        let current = ClientState.selectedSession state

        let defaultValues =
            ClientEditors.defaultValues frame.actions.target panelState state

        let modelChoiceList = settingsChoices _.model_choices

        let effortChoiceList =
            let raw = settingsChoices _.reasoning_choices |> List.filter ((<>) "")
            if raw.IsEmpty then [ "low"; "medium"; "high" ] else raw

        let filterQuery = (draftFor PanelField.SettingsFilter).Trim()

        let matchesFilter (label: string) (rawKey: string) (value: string) =
            filterQuery = ""
            || label.Contains(filterQuery, StringComparison.OrdinalIgnoreCase)
            || rawKey.Contains(filterQuery, StringComparison.OrdinalIgnoreCase)
            || value.Contains(filterQuery, StringComparison.OrdinalIgnoreCase)

        let emptyDisplay (name: SettingField) =
            match name with
            | SettingField.ReasoningEffort -> "default"
            | SettingField.Tools -> "none"
            | _ -> "not set"

        let effSessionModel = defaultArg view.model ""
        let effSessionEffort = defaultArg view.effort ""

        let rawSessionTools =
            current
            |> Option.map (fun s -> String.concat ", " s.binding.tools)
            |> Option.defaultValue ""

        let applySessionField (field: SettingField) (rawVal: string) =
            match field with
            | SettingField.Model ->
                if not (String.IsNullOrWhiteSpace rawVal) then
                    dispatch (ClientAction.SetBinding(None, Some(rawVal.Trim()), None))
            | SettingField.Workdir -> dispatch (ClientAction.SetBinding(Some rawVal, None, None))
            | SettingField.ReasoningEffort when String.IsNullOrWhiteSpace rawVal -> dispatch ClientAction.ClearEffort
            | SettingField.ReasoningEffort -> dispatch (ClientAction.SetBinding(None, None, Some(rawVal.Trim())))
            | SettingField.Tools ->
                let values =
                    rawVal.Split([| '\n'; ',' |], StringSplitOptions.RemoveEmptyEntries)
                    |> Array.map _.Trim()
                    |> Array.filter ((<>) "")
                    |> Array.toList
                    |> Some

                control (fun session ->
                    ControlRequest.Bind(
                        session,
                        { BindingRequest.empty with
                            tools = values }
                    ))
            | _ -> ()

        let openSessionInline (field: SettingField) (initialVal: string) =
            change (PanelAction.SetSettingsScope SettingsScope.Session)
            change (PanelAction.SelectSessionField(field, initialVal))

        let openDefaultInline (field: SettingField) (initialVal: string) =
            change (PanelAction.SetSettingsScope SettingsScope.Defaults)
            change (PanelAction.SelectDefaultField(field, initialVal, settingsVersion))

        let applyDefaultProviderDirectly (nextKind: string) =
            let latest = currentState ()

            if not (ClientRequests.savingDefaults latest) && settingsVersion <> "" then
                let latestSettings =
                    latest.panel
                    |> Option.bind _.data
                    |> Option.bind ClientPanelData.settings
                    |> Option.orElse settings

                let savedModel = SettingFields.savedField SettingField.Model latestSettings

                let savedKeyEnv =
                    SettingFields.savedField SettingField.KeyEnvironment latestSettings

                let savedAuthFile = SettingFields.savedField SettingField.AuthFile latestSettings
                let savedBaseUrl = SettingFields.savedField SettingField.BaseUrl latestSettings

                change PanelAction.DiscardDefaults
                editDefault SettingField.Kind nextKind

                if nextKind = "stub" then
                    if savedModel <> "stub" then
                        editDefault SettingField.Model "stub"

                    if savedKeyEnv <> "" then
                        editDefault SettingField.KeyEnvironment ""

                    if savedAuthFile <> "" then
                        editDefault SettingField.AuthFile ""

                    if savedBaseUrl = "" || builtInBaseUrls.Contains(savedBaseUrl.TrimEnd('/')) then
                        editDefault SettingField.BaseUrl ""
                elif nextKind = "openai-chatgpt" then
                    if savedModel = "" || savedModel = "stub" then
                        editDefault SettingField.Model "gpt-5.4"

                    if savedKeyEnv <> "" then
                        editDefault SettingField.KeyEnvironment ""

                    if savedBaseUrl <> "https://api.openai.com/v1" then
                        editDefault SettingField.BaseUrl ""
                else
                    if savedModel = "" || savedModel = "stub" then
                        editDefault SettingField.Model (defaultModelFor nextKind)

                    if savedAuthFile <> "" then
                        editDefault SettingField.AuthFile ""

                    match defaultKeyEnvFor nextKind with
                    | Some reqEnv when savedKeyEnv = "" || builtInKeyEnvs.Contains savedKeyEnv ->
                        if savedKeyEnv <> reqEnv then
                            editDefault SettingField.KeyEnvironment reqEnv
                    | _ -> ()

                    if savedBaseUrl = "" || builtInBaseUrls.Contains(savedBaseUrl.TrimEnd('/')) then
                        editDefault SettingField.BaseUrl ""

                dispatch ClientAction.ApplyDefaults

        let applyDefaultFieldDirectly (name: SettingField) (nextVal: string) =
            let latest = currentState ()

            if not (ClientRequests.savingDefaults latest) && settingsVersion <> "" then
                change PanelAction.DiscardDefaults
                editDefault name nextVal
                dispatch ClientAction.ApplyDefaults

        // Each row carries (rowId, renderedText, onActivate, onStepDelta)
        let allRows =
            [ // --- Current Session rows ---
              let sModelText = if effSessionModel = "" then "not set" else effSessionModel

              let sModelDisplay =
                  if not modelChoiceList.IsEmpty then
                      stepL + sModelText + stepR
                  else
                      sModelText

              if matchesFilter "Session · Model" "model" sModelDisplay then
                  yield
                      "session:model",
                      formatMenuRow frame.width "Session · Model" sModelDisplay,
                      (fun () -> openSessionInline SettingField.Model effSessionModel),
                      (fun delta ->
                          if not modelChoiceList.IsEmpty then
                              let latestEff = defaultArg (ClientState.conversation (currentState ())).model ""

                              cycleChoice modelChoiceList latestEff delta
                              |> Option.iter (fun nextVal ->
                                  if nextVal <> "" && nextVal <> latestEff then
                                      applySessionField SettingField.Model nextVal))

              let sEffortDisplay =
                  stepL
                  + (if effSessionEffort = "" then
                         "default"
                     else
                         effSessionEffort)
                  + stepR

              if matchesFilter "Session · Reasoning effort" "reasoning_effort" sEffortDisplay then
                  yield
                      "session:reasoning_effort",
                      formatMenuRow frame.width "Session · Reasoning effort" sEffortDisplay,
                      (fun () -> openSessionInline SettingField.ReasoningEffort effSessionEffort),
                      (fun delta ->
                          let latestEff = defaultArg (ClientState.conversation (currentState ())).effort ""

                          cycleChoice ("" :: effortChoiceList) latestEff delta
                          |> Option.iter (fun nextVal ->
                              if nextVal <> latestEff then
                                  applySessionField SettingField.ReasoningEffort nextVal))

              let sWorkdirDisplay = if view.workdir = "" then "not set" else view.workdir

              if matchesFilter "Session · Working directory" "workdir" sWorkdirDisplay then
                  yield
                      "session:workdir",
                      formatMenuRow frame.width "Session · Working directory" sWorkdirDisplay,
                      (fun () -> openSessionInline SettingField.Workdir view.workdir),
                      ignore

              match current with
              | Some s ->
                  let sToolsDisplay = if rawSessionTools = "" then "none" else rawSessionTools

                  if matchesFilter "Session · Allowed tools" "tools" sToolsDisplay then
                      yield
                          "session:tools",
                          formatMenuRow frame.width "Session · Allowed tools" sToolsDisplay,
                          (fun () -> openSessionInline SettingField.Tools rawSessionTools),
                          ignore

                  let isRootBudget = s.budget_owner = s.session && s.state <> SessionRunState.Closed

                  let budgetVal =
                      s.budget_limit |> Option.map string<int64> |> Option.defaultValue "No limit"

                  if matchesFilter "Session · Token budget" "budget" budgetVal then
                      yield
                          "session:budget",
                          formatMenuRow frame.width "Session · Token budget" budgetVal,
                          (fun () ->
                              if isRootBudget then
                                  let initBudget =
                                      s.budget_limit |> Option.map string<int64> |> Option.defaultValue ""

                                  change (PanelAction.SelectSessionBudget initBudget)
                              elif not (String.IsNullOrEmpty s.budget_owner) then
                                  dispatch (
                                      ClientAction.VisitSession(
                                          s.budget_owner,
                                          ClientAction.OpenPanel PanelKind.Settings
                                      )
                                  )),
                          ignore
              | None -> ()

              // --- Global Default rows ---
              for name in
                  [ SettingField.Kind
                    SettingField.Model
                    SettingField.ReasoningEffort
                    SettingField.KeyEnvironment
                    SettingField.AuthFile
                    SettingField.BaseUrl
                    SettingField.ContextWindow
                    SettingField.MaxTokens
                    SettingField.LocalRoot ] do
                  let savedVal = SettingFields.savedField name settings
                  let curVal = defaultValues.TryFind name |> Option.defaultValue savedVal

                  let rawSingle = curVal.Replace("\n", ", ")
                  let baseShown = if rawSingle = "" then emptyDisplay name else rawSingle

                  let choiceRingOpt =
                      match name with
                      | SettingField.Kind -> Some providerPresets
                      | SettingField.Model when not modelChoiceList.IsEmpty -> Some modelChoiceList
                      | SettingField.ReasoningEffort -> Some("" :: effortChoiceList)
                      | _ -> None

                  let shownVal =
                      if choiceRingOpt.IsSome then
                          stepL + baseShown + stepR
                      else
                          baseShown

                  let rowLabel = "Global · " + name.label

                  if matchesFilter rowLabel name.key shownVal then
                      yield
                          "default:" + name.key,
                          formatMenuRow frame.width rowLabel shownVal,
                          (fun () -> openDefaultInline name curVal),
                          (fun delta ->
                              choiceRingOpt
                              |> Option.iter (fun ring ->
                                  let latestSettings =
                                      (currentState ()).panel
                                      |> Option.bind _.data
                                      |> Option.bind ClientPanelData.settings
                                      |> Option.orElse settings

                                  let latestSaved = SettingFields.savedField name latestSettings

                                  cycleChoice ring latestSaved delta
                                  |> Option.iter (fun nextVal ->
                                      if nextVal <> latestSaved then
                                          if name = SettingField.Kind then
                                              applyDefaultProviderDirectly nextVal
                                          else
                                              applyDefaultFieldDirectly name nextVal))) ]

        rows.Add(renderSectionHeader frame "Session & Global Configuration")

        let fieldsSlot =
            { panel = panel.name
              slot = PanelListSlot.SettingsFields }

        let focusedRowId =
            panel.view.listSelections.TryFind fieldsSlot
            |> Option.filter (fun saved -> allRows |> List.exists (fun (id, _, _, _) -> id = saved))
            |> Option.defaultWith (fun () ->
                allRows
                |> List.tryHead
                |> Option.map (fun (id, _, _, _) -> id)
                |> Option.defaultValue "")

        let fieldsList =
            listNamed
                PanelListSlot.SettingsFields
                (allRows |> List.map (fun (rowId, text, activate, _) -> rowId, text, activate))
            |> Ui.bind (fun bindings ->
                let stepCurrent delta () =
                    let latestPage = renderLivePage frame ()

                    let selectedId =
                        latestPage.view.listSelections.TryFind fieldsSlot
                        |> Option.defaultWith (fun () ->
                            allRows
                            |> List.tryHead
                            |> Option.map (fun (id, _, _, _) -> id)
                            |> Option.defaultValue "")

                    allRows
                    |> List.tryFind (fun (id, _, _, _) -> id = selectedId)
                    |> Option.iter (fun (_, _, _, step) -> step delta)

                TerminalKeys.bindPress bindings (KeyPress.Of Key.Left) (invoke (stepCurrent -1))
                TerminalKeys.bindPress bindings (KeyPress.Of Key.Right) (invoke (stepCurrent 1)))

        rows.Add(fieldsList)

        let applyInline () =
            if editingBudget then
                let proposed = fieldText PanelField.TokenBudget (draftFor PanelField.TokenBudget)

                match Int64.TryParse proposed with
                | true, value when value >= 0L ->
                    control (fun session -> ControlRequest.Budget(session, value))
                    change PanelAction.ClearSelectedField
                | _ ->
                    dispatch (
                        ClientAction.ValidationFailed(
                            ClientOperation.Budget,
                            "Enter a nonnegative integer total token budget."
                        )
                    )
            else
                match selectedField with
                | Some field ->
                    if settingsScope = SettingsScope.Session then
                        applySessionField field (liveDraft ())
                        change PanelAction.ClearSelectedField
                    elif not savingDefaults then
                        let textVal = liveDraft ()
                        let savedVal = SettingFields.savedField field settings

                        let versionChanged =
                            defaultsDraft |> Option.exists (fun d -> d.version <> settingsVersion)

                        if
                            textVal = savedVal
                            && not versionChanged
                            && (defaultsDraft |> Option.forall (fun d -> d.fields.Count <= 1))
                        then
                            change PanelAction.DiscardDefaults
                            change PanelAction.ClearSelectedField
                        else
                            editDefault field textVal
                            dispatch ClientAction.ApplyDefaults
                | None -> ()

        if editingBudget then
            rows.Add(
                renderEntryAcceptWithLabel
                    frame
                    "budget"
                    "Edit · Token budget"
                    PanelField.TokenBudget
                    (draftFor PanelField.TokenBudget)
                    applyInline
            )
        else
            match selectedField with
            | Some field ->
                let scopeName, panelField =
                    if settingsScope = SettingsScope.Defaults then
                        "Global", PanelField.Default field
                    else
                        "Session", PanelField.Session field

                rows.Add(
                    renderEntryAcceptWithLabel
                        frame
                        field.key
                        ("Edit · " + field.label + " · " + scopeName)
                        panelField
                        (liveDraft ())
                        applyInline
                )
            | None -> ()

        if savingDefaults then
            rows.Add(mutedNote frame "Saving defaults. New edits remain in the draft.")

        match defaultsDraft with
        | Some draft when draft.version <> settingsVersion ->
            for name in defaultValues.Keys do
                rows.Add(mutedNote frame ("Saved " + name.key + ": " + SettingFields.savedField name settings))

            rows.Add(
                buttons
                    [ button "Keep edits against current version" (fun () ->
                          change (PanelAction.ReviewDefaults settingsVersion)
                          dispatch ClientAction.ApplyDefaults
                          change PanelAction.ClearSelectedField) ]
            )
        | _ -> ()

        let activeDescRowId =
            if editingBudget then
                "session:budget"
            else
                match selectedField with
                | Some field ->
                    let pfx =
                        if settingsScope = SettingsScope.Defaults then
                            "default:"
                        else
                            "session:"

                    pfx + field.key
                | None -> focusedRowId

        rows.Add(
            Ui.spans
                Clip
                [ [ Ui.span (String.replicate (max 1 frame.width) "─") (TerminalTheme.foreground frame.palette.Hairline) ] ]
            |> Ui.fixedHeight 1
        )

        rows.Add(
            Ui.spans
                Ellipsis
                [ [ Ui.span
                        (safeDisplay (rowDescription current.IsSome activeDescRowId))
                        (TerminalTheme.foreground frame.palette.Muted) ] ]
            |> Ui.fixedHeight 1
        )

        rows.Add(
            renderMenuHint
                frame
                (if editingBudget || selectedField.IsSome then
                     "Enter save · Esc cancel"
                 else
                     "↑↓ row · ←→ apply · Enter edit · Esc back")
        )
