namespace Galatea.Tui

open System
open Galatea.Terminal
open Galatea.Protocol

open PanelControls

module internal SettingsPanel =
    let private rowDescription (hasSession: bool) =
        function
        | Some(PanelField.Session SettingField.Model) -> "Active model for this Session; takes effect on the next turn."
        | Some(PanelField.Session SettingField.ReasoningEffort) ->
            "Thinking depth for this Session (default uses the model standard)."
        | Some(PanelField.Session SettingField.Workdir) ->
            if hasSession then
                "Workspace directory bound to this Session."
            else
                "Workspace directory bound when starting this conversation."
        | Some(PanelField.Session SettingField.Tools) ->
            "Explicit tool allowlist for this Session (comma or newline separated)."
        | Some(PanelField.TokenBudget) -> "Maximum total tokens shared by this root Session and its subagents."
        | Some(PanelField.Default SettingField.Kind) ->
            "Default provider protocol saved to config.json (restart backend to apply)."
        | Some(PanelField.Default SettingField.Model) ->
            "Default model for new Sessions in config.json (restart backend to apply)."
        | Some(PanelField.Default SettingField.ReasoningEffort) ->
            "Default thinking depth in config.json (restart backend to apply)."
        | Some(PanelField.Default SettingField.KeyEnvironment) ->
            "Environment variable name holding your API key (e.g. OPENAI_API_KEY)."
        | Some(PanelField.Default SettingField.AuthFile) ->
            "Absolute path to OAuth token file (used by openai-chatgpt only)."
        | Some(PanelField.Default SettingField.BaseUrl) ->
            "HTTPS API endpoint in config.json (leave blank for provider default)."
        | Some(PanelField.Default SettingField.ContextWindow) ->
            "Model context window in tokens; automatic compaction runs when a request plus max tokens reaches it."
        | Some(PanelField.Default SettingField.MaxTokens) ->
            "Max output tokens per model reply (must stay below context window)."
        | Some(PanelField.Default SettingField.LocalRoot) ->
            "Optional host directory confining local file tools and instructions."
        | _ -> "Select a row to edit or use Left/Right to switch options immediately."

    let view (frame: PanelRenderFrame) (settings: SettingsSnapshot option) =
        let state = frame.state
        let panel = frame.panel
        let dispatch = renderDispatch frame

        let change = renderChangePage frame
        let view = ClientState.conversation state
        let editing = panel.settingField
        let listNamed = renderMenuList frame

        [ yield (renderInspectorTabs frame)

          if panel.notice.IsNone && (settings |> Option.exists _.restart_required) then
              yield (renderBlastRadiusBanner frame "Restart required" "Saved config.json differs from running backend.")

          yield (renderPanelEntry frame "Filter" PanelField.SettingsFilter "" None)

          let stepL, stepR = "◂ ", " ▸"
          let current = ClientState.selectedSession state

          let filterQuery = (ClientEditors.pageText panel PanelField.SettingsFilter "").Trim()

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

          let openInline field value =
              change (PanelAction.EditSetting(field, value))

          let allRows =
              [ // --- Current Session rows ---
                let sModelText = if effSessionModel = "" then "not set" else effSessionModel

                let canStepModel = not (SettingFields.modelChoices settings).IsEmpty

                let sModelDisplay =
                    if canStepModel then
                        stepL + sModelText + stepR
                    else
                        sModelText

                if matchesFilter "Session · Model" "model" sModelDisplay then
                    yield
                        PanelField.Session SettingField.Model,
                        ("Session · Model",
                         if canStepModel then
                             panelValue PanelTone.SecondaryAccent sModelDisplay
                         elif effSessionModel = "" then
                             subdued sModelDisplay
                         else
                             emphasized sModelDisplay),
                        (fun () -> openInline (PanelField.Session SettingField.Model) effSessionModel),
                        canStepModel

                let sEffortDisplay =
                    stepL
                    + (if effSessionEffort = "" then
                           "default"
                       else
                           effSessionEffort)
                    + stepR

                if matchesFilter "Session · Reasoning effort" "reasoning_effort" sEffortDisplay then
                    yield
                        PanelField.Session SettingField.ReasoningEffort,
                        ("Session · Reasoning effort", panelValue PanelTone.SecondaryAccent sEffortDisplay),
                        (fun () -> openInline (PanelField.Session SettingField.ReasoningEffort) effSessionEffort),
                        true

                let sWorkdirDisplay = if view.workdir = "" then "not set" else view.workdir

                if matchesFilter "Session · Working directory" "workdir" sWorkdirDisplay then
                    yield
                        PanelField.Session SettingField.Workdir,
                        ("Session · Working directory",
                         panelValue
                             (if view.workdir = "" then
                                  PanelTone.Muted
                              else
                                  PanelTone.Accent)
                             sWorkdirDisplay),
                        (fun () -> openInline (PanelField.Session SettingField.Workdir) view.workdir),
                        false

                match current with
                | Some s ->
                    let sToolsDisplay = if rawSessionTools = "" then "none" else rawSessionTools

                    if matchesFilter "Session · Allowed tools" "tools" sToolsDisplay then
                        yield
                            PanelField.Session SettingField.Tools,
                            ("Session · Allowed tools",
                             panelValue
                                 (if rawSessionTools = "" then
                                      PanelTone.Muted
                                  else
                                      PanelTone.Accent)
                                 sToolsDisplay),
                            (fun () -> openInline (PanelField.Session SettingField.Tools) rawSessionTools),
                            false

                    let isRootBudget = s.root = s.session && s.state <> SessionRunState.Closed

                    let root = ClientState.budgetOwner s state

                    let budgetVal =
                        match root with
                        | Some owner -> owner.budget_limit |> Option.map string<int64> |> Option.defaultValue "No limit"
                        | None -> "Unavailable"

                    if matchesFilter "Session · Token budget" "budget" budgetVal then
                        yield
                            PanelField.TokenBudget,
                            ("Session · Token budget",
                             if root |> Option.forall (fun owner -> owner.budget_limit.IsNone) then
                                 subdued budgetVal
                             else
                                 emphasized budgetVal),
                            (fun () ->
                                if isRootBudget then
                                    let initBudget =
                                        s.budget_limit |> Option.map string<int64> |> Option.defaultValue ""

                                    openInline PanelField.TokenBudget initBudget
                                else
                                    dispatch (
                                        ClientAction.VisitSession(s.root, SessionDestination.Panel PanelKind.Settings)
                                    )),
                            false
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
                    let curVal = SettingFields.savedField name settings

                    let rawSingle = curVal.Replace("\n", ", ")
                    let baseShown = if rawSingle = "" then emptyDisplay name else rawSingle

                    let field = PanelField.Default name
                    let hasChoices = not (SettingFields.choices settings field).IsEmpty

                    let shownVal = if hasChoices then stepL + baseShown + stepR else baseShown

                    let rowLabel = "Global · " + name.label

                    if matchesFilter rowLabel name.key shownVal then
                        yield
                            field,
                            (rowLabel,
                             if hasChoices then
                                 panelValue PanelTone.SecondaryAccent shownVal
                             elif rawSingle = "" then
                                 subdued shownVal
                             else
                                 emphasized shownVal),
                            (fun () -> openInline field curVal),
                            hasChoices ]

          yield (renderSectionHeader frame "Session & Global Configuration")

          let fieldsSlot =
              { panel = panel.name
                slot = PanelListSlot.SettingsFields }

          let focusedField =
              panel.listSelections.TryFind fieldsSlot
              |> Option.bind (fun saved -> allRows |> List.tryFind (fun (field, _, _, _) -> field.key = saved))
              |> Option.orElseWith (fun () -> List.tryHead allRows)
              |> Option.map (fun (field, _, _, _) -> field)

          let fieldsList =
              listNamed
                  PanelListSlot.SettingsFields
                  (allRows
                   |> List.map (fun (field, text, activate, _) -> field.key, text, activate))
              |> Ui.bind (fun bindings ->
                  let stepCurrent delta () =
                      bindings.SelectedListIndex()
                      |> Option.bind (fun index -> List.tryItem index allRows)
                      |> Option.iter (fun (field, _, _, canStep) ->
                          if canStep then
                              dispatch (ClientAction.StepSetting(field, delta)))

                  TerminalKeys.bindPress bindings (KeyPress.Of Key.Left) (stepCurrent -1)
                  TerminalKeys.bindPress bindings (KeyPress.Of Key.Right) (stepCurrent 1))

          yield (fieldsList)

          let applyInline () =
              dispatch ClientAction.SubmitInlineSetting

          for field in Option.toList editing do
              let label =
                  match field with
                  | PanelField.TokenBudget -> "Edit · Token budget"
                  | PanelField.Session name -> "Edit · " + name.label + " · Session"
                  | PanelField.Default name -> "Edit · " + name.label + " · Global"
                  | _ -> field.key

              yield (renderPageEntryAccept frame label field "" applyInline)

          if ClientRequests.savingDefaults state then
              yield (mutedNote frame "Saving default setting…")

          let describedField = editing |> Option.orElse focusedField

          yield
              (Ui.spans
                  Clip
                  [ [ Ui.span
                          (String.replicate (max 1 frame.width) "─")
                          (TerminalTheme.foreground frame.palette.Hairline) ] ]
               |> Ui.fixedHeight 1)

          yield
              (Ui.spans
                  Ellipsis
                  [ [ Ui.span
                          (safeDisplay (rowDescription current.IsSome describedField))
                          (TerminalTheme.foreground frame.palette.Muted) ] ]
               |> Ui.fixedHeight 1)

          yield
              (renderMenuHint
                  frame
                  (if editing.IsSome then
                       "Enter save · Esc cancel"
                   else
                       "↑↓ row · ←→ apply · Enter edit · Esc back")) ]
