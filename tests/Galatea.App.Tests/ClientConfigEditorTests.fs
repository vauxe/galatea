module Galatea.App.ClientConfigEditorTests

open System
open System.Collections.Generic
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Expecto
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui
open Galatea.TestSupport

open Galatea.App.ClientTestFixture
open Galatea.App.ClientTestFixture.Config

let private multilineTargets =
    [
        SettingsDetail.Instructions, ConfigFieldId.Instructions, ".md"
        SettingsDetail.Rules, ConfigFieldId.Rules RuleGroup.Allow, ".txt"
        SettingsDetail.Rules, ConfigFieldId.Rules RuleGroup.Ask, ".txt"
        SettingsDetail.Rules, ConfigFieldId.Rules RuleGroup.Deny, ".txt"
        SettingsDetail.Rules, ConfigFieldId.Classifier ClassifierField.Environment, ".txt"
        SettingsDetail.Rules, ConfigFieldId.Classifier ClassifierField.Allow, ".txt"
        SettingsDetail.Rules, ConfigFieldId.Classifier ClassifierField.Block, ".txt"
        SettingsDetail.Shell, ConfigFieldId.ShellPassEnv, ".txt"
        SettingsDetail.Mount None, ConfigFieldId.Mount MountField.Arguments, ".txt"
        SettingsDetail.Mount None, ConfigFieldId.Mount MountField.Environment, ".txt"
    ]

let private sessionAndDraft model effort =
    let original = QueryResponseFixtures.snapshot "root"

    let active =
        { original with
            binding =
                { original.binding with
                    provider = Some "openai"
                    model = model
                    reasoning_effort = Some effort
                }
        }

    let session =
        withSession active
        |> apply (ClientAction.OpenPanel PanelKind.Settings)
        |> QueryResponseFixtures.configured settings

    let draft =
        config ()
        |> ClientConversations.change "draft" (fun view ->
            view
            |> ConversationState.editDraft (fun draft -> { draft with setup.model = Some model })
            |> ConversationState.editDraft (fun draft ->
                { draft with
                    setup.reasoning_effort = Change.Set effort
                }))

    [ session; draft ]

let private expectEffortSave model expected initial updated effects =
    let saves =
        match (ClientState.conversation initial).session with
        | Some session ->
            match requests effects with
            | [ Request.Control(id, ControlRequest.Bind(target, patch)) ] ->
                Expect.equal
                    (target, patch)
                    (session,
                     { BindingRequest.empty with
                         reasoning_effort = Change.replace expected
                     })
                    "Bind changes only Session effort before saving defaults"

                receive
                    (ServerFrame.Reply(id, HostReply.Accepted(AdmissionKind.Control, session, "control-" + id, 0L)))
                    updated
                |> snd
            | other -> failtestf "Expected an effort Bind, got %O" other
        | None ->
            let view = ClientState.conversation updated

            match view.binding with
            | Conversation.Draft draft ->
                Expect.equal draft.setup.reasoning_effort (Change.replace expected) "draft effort patch"
            | Conversation.Bound _ -> failtest "Expected a draft"

            let _, _, effort = ClientState.conversationBinding updated view
            Expect.equal effort expected "effective draft effort"
            effects

    let _, version, sections = defaultSave saves
    Expect.equal version settings.version "uses the loaded configuration version"

    Expect.equal
        sections
        [
            ConfigurationSection.Model(
                Some
                    { settings.config.model.Value with
                        model = model
                        reasoning_effort = expected
                    }
            )
        ]
        "writes the current model and effort, retaining the other model options"

let private formTests =
    testList
        "forms"
        [
            for label, create, expected in
                [
                    "Draft instructions",
                    (fun () -> config () |> detail SettingsDetail.Instructions),
                    ClientAction.Detail DetailAction.Save
                    "Allow rules",
                    (fun () -> config () |> detail SettingsDetail.Rules),
                    ClientAction.Detail DetailAction.Save
                    "Provider",
                    (fun () -> config () |> detail (SettingsDetail.Provider None)),
                    ClientAction.Detail DetailAction.Save
                    "Provider auth path",
                    (fun () ->
                        config ()
                        |> detail (SettingsDetail.Provider None)
                        |> setField (field (ConfigFieldId.Provider ProviderField.Kind)) "chatgpt"),
                    ClientAction.Detail DetailAction.Save
                    "Profile.New",
                    (fun () ->
                        initial ()
                        |> PanelRouter.openPanel (PanelPage.ProfileDetail(ProfileForm.Create ProfileDetail.New))),
                    ClientAction.Detail DetailAction.Save
                    "Profile.Edit",
                    (fun () ->
                        initial ()
                        |> PanelRouter.openPanel (
                            PanelPage.ProfileDetail(ProfileForm.Create(ProfileDetail.Edit("reviewer", None, None)))
                        )),
                    ClientAction.Detail DetailAction.Save
                ] do
                testCase ("Ctrl+S saves from every control in " + label)
                <| fun () ->
                    let state = create ()
                    let actions = ResizeArray<ClientAction>()
                    let _, tree = frame 110 50 actions.Add state
                    let controls = UiLayout.focusables (UiFocus.scopeOf tree) ""
                    Expect.isNonEmpty controls "form has focusable controls"

                    for control in controls do
                        actions.Clear()
                        Expect.isTrue (tryPressFocused "Ctrl+S" control.Key tree) ("save from " + control.Key)

                        Expect.equal
                            (actions |> Seq.toList |> List.collect actionsOnly)
                            [ expected ]
                            ("exactly one save from " + control.Key)
            testCase "Config effort follows active model capabilities and opens manual settings for unknown models"
            <| fun () ->
                let field = FormField.Session SettingField.ReasoningEffort

                let state model effort =
                    let saved =
                        settings.saved
                        |> Option.map (fun saved -> { saved with reasoning_effort = effort })

                    config ()
                    |> QueryResponseFixtures.configured { settings with saved = saved }
                    |> ClientConversations.change
                        "draft"
                        (ConversationState.editDraft (fun draft -> { draft with setup.model = Some model }))

                let choices = SettingsActions.settingChoices field

                let live: AvailableModel =
                    {
                        slug = "gpt-5.4-mini"
                        display_name = "Proxy"
                        reasoning_levels = Some [ "small"; "large" ]
                        context_window = None
                        default_reasoning_level = Some "small"
                    }

                let cached =
                    state live.slug None
                    |> ClientState.cacheModels (Some settings) "openai" [ live ]

                let expected current levels =
                    Some(SettingChoice.Effort current, List.map SettingChoice.Effort levels)

                Expect.equal (choices cached) (expected "small" [ "small"; "large" ]) "live tiers and real default"

                let refreshed =
                    state live.slug (Some "xhigh")
                    |> ClientState.cacheModels
                        (Some settings)
                        "openai"
                        [
                            { live with
                                reasoning_levels = Some [ "low"; "high" ]
                            }
                        ]

                Expect.equal (choices refreshed) (expected "xhigh" [ "low"; "high" ]) "only live choices"

                Expect.stringContains
                    (fst (frame 110 40 ignore refreshed))
                    "xhigh (unsupported)"
                    "stale binding is visible"

                let tone state =
                    let spec = list state

                    let index =
                        spec.Items |> Seq.findIndex (fun row -> row.StartsWith "Reasoning effort")

                    let _, _, style = List.exactlyOne spec.StyledRanges[index]
                    style

                Expect.equal (tone refreshed) ListRangeStyle.Attention "stale effort has the warning tone"

                let picker, _ = SettingsActions.openSettingChoice field refreshed

                match picker.panel.Value.state with
                | PanelPage.ChoicePicker choices ->
                    Expect.equal
                        (choices.options |> List.map _.key, choices.selected)
                        ([ "low"; "high" ], Some "low")
                        "Enter opens on a supported tier"
                | _ -> failtest "Expected live tier choices"

                for delta, expected in [ -1, "high"; 1, "low" ] do
                    let stepped, _ = SettingsActions.actStepSetting field delta refreshed

                    Expect.equal (QueryResponseFixtures.effort stepped) (Some expected) "step into the valid list"

                for model, label, expectedTone in
                    [
                        live.slug, "Not supported", ListRangeStyle.Muted
                        "private", "Manual", ListRangeStyle.Accent
                    ] do
                    let current =
                        state model None
                        |> ClientState.cacheModels
                            (Some settings)
                            "openai"
                            [
                                { live with
                                    reasoning_levels = Some []
                                    default_reasoning_level = None
                                }
                            ]

                    let screen, _ = frame 100 40 ignore current
                    Expect.stringContains screen label "visible effort row"
                    Expect.equal (tone current) expectedTone label
                    Expect.isNone (choices current) "no synthetic choice ring"

                let screen, _ = frame 100 40 ignore (state "private" (Some "custom"))
                Expect.stringContains screen "custom ›" "manual effort opens advanced settings"

            testCase "Config, its choices, Model, the horizon and Status render the active effort style"
            <| fun () ->
                let field = FormField.Session SettingField.ReasoningEffort
                let tiers = [ "none"; "minimal"; "low"; "medium"; "high"; "xhigh"; "max"; "ultra" ]

                let model: AvailableModel =
                    {
                        slug = "echo"
                        display_name = "Echo"
                        reasoning_levels = Some tiers
                        context_window = None
                        default_reasoning_level = Some "low"
                    }

                let configured =
                    config ()
                    |> ClientState.cacheModels (Some settings) "openai" [ model ]
                    |> ClientConversations.change
                        "draft"
                        (ConversationState.editDraft (fun draft ->
                            { draft with
                                setup.reasoning_effort = Change.Set "ultra"
                            }))

                let picker, _ = SettingsActions.openSettingChoice field configured
                let modelPicker = openPicker configured
                let status = configured |> apply (ClientAction.OpenPanel PanelKind.Status)

                for background in [ Some(18uy, 20uy, 26uy); Some(250uy, 250uy, 250uy); None ] do
                    let palette = TerminalTheme.createForBackground background
                    let expected = TerminalTheme.reasoningEffortStyle palette "ultra"

                    let expectCell (buffer: CellBuffer) x y (style: Style) label =
                        let cell = buffer[x, y]

                        Expect.equal
                            (cell.Style.Foreground, cell.Style.Attributes)
                            (style.Foreground, style.Attributes)
                            label

                    let expectRow state (label: string) (value: string) =
                        let buffer, _ = drawFrame palette 120 48 ignore state

                        let y =
                            [ 0 .. buffer.Height - 1 ]
                            |> List.find (fun y ->
                                (buffer.RowText y).Contains label && (buffer.RowText y).Contains value)

                        let row = buffer.RowText y

                        let col =
                            TextWidth.measure (row.Substring(0, row.IndexOf(value, StringComparison.Ordinal)))

                        expectCell buffer col y (TerminalTheme.reasoningEffortStyle palette value) label

                    expectRow configured "Reasoning effort" "ultra"
                    expectRow modelPicker "Reasoning effort" "ultra"
                    expectRow status "Reasoning effort" "ultra"

                    let defaultEffort =
                        ClientConversations.change
                            "draft"
                            (ConversationState.editDraft (fun draft ->
                                { draft with
                                    setup.reasoning_effort = Change.Keep
                                }))
                            status

                    expectRow defaultEffort "Reasoning effort" "low"
                    let horizon = BottomChrome.horizonSpans palette 120 0 configured

                    Expect.equal
                        (horizon |> List.find (fun span -> span.Text = "ultra")).Style
                        expected
                        "horizon preserves weight"

                    let buffer, tree = drawFrame palette 120 48 ignore picker
                    let node = find (PanelList.Choices.terminalKey) tree

                    match node.Element.Node with
                    | ListBox spec ->
                        let expectedRanges =
                            tiers
                            |> List.mapi (fun index effort ->
                                let style = ListRangeStyle.Value(TerminalTheme.reasoningEffortStyle palette effort)
                                index, [ 0, effort.Length, style ])
                            |> Map.ofList

                        Expect.equal
                            (Seq.toList spec.Items, spec.StyledRanges)
                            (tiers, expectedRanges)
                            "every choice styles its full label"

                        let view = UiPrepare.update picker.interaction.terminal.View tree

                        for offset in 0 .. node.Bounds.Height - 1 do
                            let index = view.ListIndexAt(node.Element.Key, spec, offset)
                            let effort = tiers[index]
                            let x, y = node.Bounds.X + 2, node.Bounds.Y + offset

                            let tier = TerminalTheme.reasoningEffortStyle palette effort
                            let cell = buffer[x, y]
                            Expect.equal cell.Text (string effort[0]) effort

                            if
                                index = spec.Selected
                                && node.Element.Key = picker.interaction.terminal.FocusedKey
                            then
                                let selection = (TerminalTheme.theme palette).ListSelected

                                if (selection.Attributes &&& TextAttributes.Reverse = TextAttributes.Reverse) then
                                    Expect.equal cell.Style selection "ANSI selection keeps reverse video"
                                else
                                    Expect.equal cell.Style.Background palette.SelectionTint effort

                                    Expect.isTrue
                                        ((cell.Style.Attributes &&& TextAttributes.Bold = TextAttributes.Bold))
                                        effort

                                    Expect.isGreaterThanOrEqual
                                        (TerminalTheme.contrast cell.Style.Foreground palette.SelectionTint)
                                        4.5
                                        effort

                                    Expect.notEqual
                                        cell.Style.Foreground
                                        selection.Foreground
                                        "selection keeps tier color"
                            else
                                expectCell buffer x y tier effort
                    | _ -> failtest "Expected a choice list"

            testCase "Focused Model effort keeps its tier color and Enter applies the chosen tier"
            <| fun () ->
                let model: AvailableModel =
                    {
                        slug = "echo"
                        display_name = "Echo"
                        reasoning_levels = Some [ "low"; "medium"; "high" ]
                        context_window = None
                        default_reasoning_level = Some "low"
                    }

                let picker =
                    config ()
                    |> ClientState.cacheModels (Some settings) "openai" [ model ]
                    |> openPicker

                let key = PanelWidgets.buttonKey picker.panel.Value "reasoning"

                for r, g, b in [ 18uy, 20uy, 26uy; 250uy, 250uy, 250uy ] do
                    let palette = TerminalTheme.createForBackground (Some(r, g, b))

                    let mutable current =
                        ClientTransition.commitTerminal
                            { picker.interaction.terminal with
                                FocusedKey = key
                            }
                            picker

                    for tier, nextKey in
                        [
                            "low", "Right"
                            "medium", "Left"
                            "low", "Right"
                            "medium", "Space"
                            "high", "Enter"
                        ] do
                        let dispatch action = current <- apply action current
                        let buffer, tree = drawFrame palette 120 48 dispatch current
                        let button = find key tree
                        Expect.equal current.interaction.terminal.FocusedKey key "effort retains focus"
                        let row = buffer.RowText button.Bounds.Y
                        let offset = row.IndexOf("‹ " + tier + " ›", StringComparison.Ordinal)
                        Expect.isGreaterThanOrEqual offset 0 tier
                        let col = TextWidth.measure (row.Substring(0, offset)) + 2
                        let style = buffer[col, button.Bounds.Y].Style
                        let expected = TerminalTheme.reasoningEffortStyle palette tier

                        Expect.equal
                            style
                            { expected with
                                Attributes = expected.Attributes ||| TextAttributes.Bold ||| TextAttributes.Underline
                            }
                            tier

                        Expect.isGreaterThanOrEqual (TerminalTheme.contrast style.Foreground (Rgb(r, g, b))) 4.5 tier

                        Expect.stringContains
                            (String.concat "\n" [ for y in 0 .. buffer.Height - 1 -> buffer.RowText y ])
                            "←→ effort"
                            "footer explains effort keys"

                        press nextKey button

                    Expect.isFalse
                        (current.panel |> Option.exists (fun panel -> panel.name = PanelKind.ModelPicker))
                        "Enter closes the model picker"

                    let _, displayedModel, effort =
                        ClientState.conversationBinding current (ClientState.conversation current)

                    Expect.equal
                        (displayedModel, effort)
                        (Some model.slug, Some "high")
                        "Enter applies the highlighted model and chosen tier"

            testCase "Enter on the Custom model row opens its editor without showing the bound model's effort"
            <| fun () ->
                let model: AvailableModel =
                    {
                        slug = "echo"
                        display_name = "Echo"
                        reasoning_levels = Some [ "low"; "high" ]
                        context_window = None
                        default_reasoning_level = Some "low"
                    }

                let mutable current =
                    config ()
                    |> ClientState.cacheModels (Some settings) "openai" [ model ]
                    |> openPicker

                let sent = ResizeArray<Request>()

                let dispatch action =
                    let next, effects = act action current
                    current <- next
                    sent.AddRange(requests effects)

                let _, tree = frame 120 48 dispatch current

                match (find pickerKey tree).Element.Node with
                | ListBox list -> list.OnFocus(list.Items |> Seq.findIndex ((=) "Custom model…"))
                | _ -> failtest "Expected the model list"

                let before = ClientState.conversation current
                let screen, tree = frame 120 48 dispatch current
                Expect.isFalse (screen.Contains "Reasoning effort") "Custom model has no reasoning control"
                press "Enter" (find pickerKey tree)
                Expect.equal current.panel.Value.settingField (Some FormField.CustomModel) "custom editor is open"

                let screen, tree = frame 120 48 ignore current
                Expect.isFalse (screen.Contains "Reasoning effort") "the custom editor keeps the slot blank"
                let editor = find (PanelKeys.entry PanelKind.ModelPicker FormField.CustomModel) tree
                let models = (find pickerKey tree).Bounds
                Expect.isGreaterThanOrEqual editor.Bounds.Y models.Bottom "the editor is below the list"

                Expect.equal (ClientState.conversation current).binding before.binding "draft binding is unchanged"

                Expect.isEmpty sent "opening the editor sends no default write"

            testCase "Status distinguishes a Session's active, stale and default effort"
            <| fun () ->
                let model: AvailableModel =
                    {
                        slug = "echo"
                        display_name = "Echo"
                        reasoning_levels = Some [ "low"; "high" ]
                        context_window = None
                        default_reasoning_level = Some "high"
                    }

                let snapshot = QueryResponseFixtures.snapshot "root"
                let palette = TerminalTheme.createForBackground (Some(250uy, 250uy, 250uy))
                let styled = TerminalTheme.reasoningEffortStyle palette

                let unsupported =
                    { model with
                        reasoning_levels = Some []
                        context_window = None
                        default_reasoning_level = None
                    }

                for discovered, effort, label, expected in
                    [
                        model, Some "high", "high", styled "high"
                        model, Some "xhigh", "xhigh (unsupported)", Style.foreground palette.Attention
                        unsupported, Some "high", "high (unsupported)", Style.foreground palette.Attention
                        model, None, "high (default)", styled "high"
                    ] do
                    let state =
                        withSession
                            { snapshot with
                                binding =
                                    { snapshot.binding with
                                        provider = Some "openai"
                                        model = model.slug
                                        reasoning_effort = effort
                                    }
                            }
                        |> ClientState.cacheModels (Some settings) "openai" [ discovered ]
                        |> apply (ClientAction.OpenPanel PanelKind.Status)

                    let buffer, _ = drawFrame palette 120 48 ignore state

                    let y =
                        [ 0 .. buffer.Height - 1 ]
                        |> List.find (fun y -> (buffer.RowText y).Contains "Reasoning effort")

                    let row = buffer.RowText y

                    let start =
                        row.IndexOf("Reasoning effort", StringComparison.Ordinal)
                        + "Reasoning effort".Length

                    let value = row.Substring(start).Trim().TrimEnd('│').TrimEnd()
                    Expect.equal value label "full Session effort label"

                    let x =
                        TextWidth.measure (row.Substring(0, row.IndexOf(label, start, StringComparison.Ordinal)))

                    for i in 0 .. label.Length - 1 do
                        Expect.equal buffer[x + i, y].Style expected label

            testCase "Config effort steps and confirms both chat and default, including the currently bound tier"
            <| fun () ->
                let field = FormField.Session SettingField.ReasoningEffort
                let model = "gpt-5.4"

                for initial in sessionAndDraft model "low" do
                    let step = act (ClientAction.StepSetting(field, 1)) initial
                    let picker = apply (ClientAction.OpenSettingChoice field) initial

                    let confirm =
                        act
                            (ClientAction.PanelMessage(
                                picker.panel.Value.scope,
                                PanelMsg.ChoicePicker(ChoicePickerAction.Confirm "low")
                            ))
                            picker

                    for (updated, effects), expected in [ step, "medium"; confirm, "low" ] do
                        expectEffortSave model (Some expected) initial updated effects

            testCase "Selecting default clears a literal unsupported effort on switch-only models"
            <| fun () ->
                let model = "qwen3.7-plus"
                let field = FormField.Session SettingField.ReasoningEffort

                let config =
                    Config.parse
                        """{"providers":{"openai":{"kind":"openai-compat","base_url":"https://dashscope.aliyuncs.com/compatible-mode/v1","key_env":"KEY"}},"model":{"provider":"openai","model":"qwen3.7-plus","context_window":32768,"max_tokens":4096}}"""
                    |> Result.defaultWith failtest

                for initial in sessionAndDraft model "default" do
                    let current =
                        QueryResponseFixtures.configured
                            { settings with
                                config = config.document
                            }
                            initial

                    for view in [ current; apply (ClientAction.OpenPanel PanelKind.Status) current ] do
                        Expect.stringContains (fst (frame 120 48 ignore view)) "default (unsupported)" "saved literal"

                    let picker = apply (ClientAction.OpenSettingChoice field) current

                    let updated, effects =
                        act
                            (ClientAction.PanelMessage(
                                picker.panel.Value.scope,
                                PanelMsg.ChoicePicker(ChoicePickerAction.Confirm "default")
                            ))
                            picker

                    expectEffortSave model None current updated effects

            testCase "Unknown model effort editor persists a custom or cleared effort for the Session and new chats"
            <| fun () ->
                let model = "team/private"

                for initial in sessionAndDraft model "prior" do
                    let selected = select (FormField.Session SettingField.ReasoningEffort).key initial
                    let actions = ResizeArray<ClientAction>()
                    let _, tree = frame 110 40 actions.Add selected
                    press "Enter" (find listKey tree)
                    let editing = actions |> Seq.fold (fun state action -> apply action state) selected
                    let entry = field ConfigFieldId.SessionEffort
                    Expect.equal (ClientState.pageText entry "" editing) "prior" "editor shows the conversation binding"

                    for text, expected in [ " new-tier ", Some "new-tier"; "  ", None ] do
                        let updated, effects =
                            editing |> setField entry text |> act (ClientAction.Detail DetailAction.Save)

                        expectEffortSave model expected initial updated effects

            testCase "Omni model selection reconciles the active Session effort with the target tiers"
            <| fun () ->
                let active = QueryResponseFixtures.snapshot "root"

                let snapshot =
                    { active with
                        binding =
                            { active.binding with
                                provider = Some "openai"
                                model = "gpt-5.5"
                                reasoning_effort = Some "high"
                            }
                    }

                let models = [ "gpt-5.4-mini"; "gpt-6-astra"; "team/private"; "proxy-limited" ]

                let configured =
                    { settings with
                        provider_models = Map.ofList [ "openai", models ]
                    }

                let limited: AvailableModel =
                    {
                        slug = "proxy-limited"
                        display_name = "Limited"
                        reasoning_levels = Some [ "tiny" ]
                        context_window = None
                        default_reasoning_level = None
                    }

                let state =
                    { withSession snapshot with
                        conversationDefaults = Some configured
                    }
                    |> ClientState.cacheModels
                        (Some configured)
                        "openai"
                        [
                            { limited with
                                slug = "gpt-5.4-mini"
                                reasoning_levels = Some []
                            }
                            limited
                        ]

                for model, expected in
                    [
                        "gpt-5.4-mini", None
                        "gpt-6-astra", Some "high"
                        "team/private", None
                        "proxy-limited", Some "tiny"
                    ] do
                    let pending, effects =
                        state
                        |> apply ClientAction.OpenOmniPalette
                        |> apply (ClientAction.SetOmniEditor(TextEditor model))
                        |> act (ClientAction.AcceptOmni None)

                    let id, patch = binding effects

                    Expect.equal
                        (patch.model, patch.reasoning_effort)
                        (Some model, Galatea.Protocol.Change.ofOverride (Some expected))
                        "Session receives an explicit reconciled effort"

                    let _, saves =
                        receive
                            (ServerFrame.Reply(
                                id,
                                HostReply.Accepted(AdmissionKind.Control, "root", "control-" + id, 0L)
                            ))
                            pending

                    let _, _, sections = defaultSave saves

                    Expect.equal
                        sections
                        [
                            ConfigurationSection.Model(
                                Some
                                    { configured.config.model.Value with
                                        model = model
                                        reasoning_effort = expected
                                    }
                            )
                        ]
                        "Omni writes the same model and reconciled effort"
            for label, create in
                [
                    "Providers",
                    (fun () -> config () |> detail (SettingsDetail.Collection SettingsCollection.Providers))
                    "SessionProfile", (fun () -> config () |> detail (SettingsDetail.SessionProfile []))
                    "Settings", config
                    "Composer", initial
                    "Profiles",
                    (fun () ->
                        initial ()
                        |> PanelRouter.openPanel (PanelPage.Profiles(ProfilesModel.Create [ "reviewer" ])))
                    "Profile.Loading",
                    (fun () ->
                        initial ()
                        |> PanelRouter.openPanel (
                            PanelPage.ProfileDetail(ProfileForm.Create(ProfileDetail.Loading "reviewer"))
                        ))
                    "Profile.ConfirmDelete",
                    (fun () ->
                        initial ()
                        |> PanelRouter.openPanel (
                            PanelPage.ProfileDetail(ProfileForm.Create(ProfileDetail.ConfirmDelete "reviewer"))
                        ))
                ] do
                testCase ("Ctrl+S stays unbound outside editable forms in " + label)
                <| fun () ->
                    let actions = ResizeArray<ClientAction>()
                    let _, tree = frame 110 50 actions.Add (create ())
                    let controls = UiLayout.focusables (UiFocus.scopeOf tree) ""
                    Expect.isNonEmpty controls "view has focusable controls"

                    for control in controls do
                        Expect.isFalse (tryPressFocused "Ctrl+S" control.Key tree) ("unbound in " + control.Key)

                    Expect.isEmpty actions "no save or other action is dispatched"
            for target, id in
                [
                    SettingsDetail.TokenBudget, ConfigFieldId.TokenBudget
                    SettingsDetail.Provider None, ConfigFieldId.Provider ProviderField.Name
                    SettingsDetail.Provider None, ConfigFieldId.Provider ProviderField.AuthFile
                ] do
                testCase (sprintf "Enter saves scalar field %O / %O" target id)
                <| fun () ->
                    let state =
                        if target = SettingsDetail.TokenBudget then
                            session ()
                            |> apply (ClientAction.OpenPanel PanelKind.Settings)
                            |> QueryResponseFixtures.configured settings
                        else
                            config ()

                    let state = detail target state

                    let state =
                        if id = ConfigFieldId.Provider ProviderField.AuthFile then
                            state |> setField (field (ConfigFieldId.Provider ProviderField.Kind)) "chatgpt"
                        else
                            state

                    let actions = ResizeArray<ClientAction>()
                    let screen, tree = frame 110 50 actions.Add state
                    let key = PanelKeys.entry PanelKind.SettingsDetail (field id)
                    Expect.isTrue (tryPressFocused "Enter" key tree) "field handles Enter"

                    Expect.equal
                        (actions |> Seq.toList |> List.collect actionsOnly)
                        [ ClientAction.Detail DetailAction.Save ]
                        "Enter directly saves once"

                    Expect.stringContains screen "↑↓ field · Enter/Ctrl+S save" "scalar keybar"
                    Expect.stringContains screen "[Esc Back]" "the keybar owns dismissal"
            for key, expected in
                [
                    "Left", "chatgpt"
                    "Right", "openai-compat"
                    "Space", "openai-compat"
                    "Enter", "openai-compat"
                ] do
                testCase ("Provider choice still steps on " + key)
                <| fun () ->
                    let state = config () |> detail (SettingsDetail.Provider None)
                    let actions = ResizeArray<ClientAction>()
                    let _, tree = frame 110 50 actions.Add state
                    let id = ConfigFieldId.Provider ProviderField.Kind

                    let control =
                        PanelKeys.button PanelKind.SettingsDetail (("detail:choice:" + id.key))

                    Expect.isTrue (tryPressFocused key control tree) "choice handles key"
                    let emitted = actions |> Seq.toList |> List.collect actionsOnly
                    Expect.equal emitted.Length 1 "one choice update"
                    Expect.isFalse (List.contains (ClientAction.Detail DetailAction.Save) emitted) "no save"
                    let next = actions |> Seq.fold (fun state action -> apply action state) state

                    Expect.equal
                        (DetailForms.read next.panel.Value id)
                        expected
                        "choice steps in the requested direction"
            for target in
                [
                    SettingsDetail.Provider None
                    SettingsDetail.TokenBudget
                    SettingsDetail.Mount None
                    SettingsDetail.Hook(HookGroup.PreToolUse, None)
                ] do
                testCase (sprintf "compact scalar fields for %O" target)
                <| fun () ->
                    let state =
                        if target = SettingsDetail.TokenBudget then
                            let root =
                                { QueryResponseFixtures.snapshot "root" with
                                    root = "root"
                                    parent = None
                                    state = SessionRunState.Idle
                                }

                            withSession root
                            |> apply (ClientAction.OpenPanel PanelKind.Settings)
                            |> QueryResponseFixtures.configured settings
                        else
                            config ()

                    let state = detail target state
                    let _, tree = frame 110 40 ignore state

                    let scalars =
                        nodes tree
                        |> Seq.filter (fun node ->
                            match node.Element.Node with
                            | Edit(spec, _) -> not spec.Multiline
                            | _ -> false)
                        |> Seq.toList

                    Expect.isNonEmpty scalars "scalar inputs exist"

                    for node in scalars do
                        Expect.equal node.Bounds.Height 1 "scalar input is one row"

                    let borders =
                        nodes tree
                        |> Seq.filter (fun node ->
                            match node.Element.Node with
                            | Bordered _ -> true
                            | _ -> false)

                    for border in borders do
                        Expect.isTrue
                            (nodes border
                             |> Seq.exists (fun node ->
                                 match node.Element.Node with
                                 | Edit(spec, _) -> spec.Multiline
                                 | _ -> false))
                            "borders only enclose multiline wells"
            for target, id, _ in multilineTargets do
                testCase (sprintf "five-row well, editor action and keybar for %O / %O" target id)
                <| fun () ->
                    let state = config () |> detail target
                    let screen, tree = frame 110 40 ignore state

                    match (find (PanelKeys.entry PanelKind.SettingsDetail (field id)) tree).Element.Node with
                    | Edit(spec, _) ->
                        Expect.equal spec.MinimumRows 5 "five-row contract"

                        Expect.isGreaterThanOrEqual
                            (find (PanelKeys.entry PanelKind.SettingsDetail (field id)) tree).Bounds.Height
                            5
                            "actual well rows"
                    | _ -> failtest "expected well"

                    let editLabel =
                        match id with
                        | ConfigFieldId.Mount MountField.Arguments -> "[Edit Args in $EDITOR]"
                        | ConfigFieldId.Mount MountField.Environment -> "[Edit Env in $EDITOR]"
                        | ConfigFieldId.Rules group -> "[Edit " + group.key + " rules in $EDITOR]"
                        | ConfigFieldId.Classifier field -> "[Edit " + field.label + " in $EDITOR]"
                        | _ -> "[Edit in $EDITOR]"

                    Expect.stringContains screen editLabel "external action visible"

                    Expect.stringContains screen "Enter newline · Ctrl+S save · Ctrl+G $EDITOR" "accurate keybar"
                    Expect.stringContains screen "[Esc Back]" "the keybar owns dismissal"
            testCase "classifier guidance can be edited and saved in a compact terminal"
            <| fun () ->
                let state = config () |> detail SettingsDetail.Rules
                let id = ConfigFieldId.Classifier ClassifierField.Block
                let entry = PanelKeys.entry PanelKind.SettingsDetail (field id)
                let panel = state.panel.Value

                let focused =
                    { state.interaction.terminal with
                        FocusedKey = panel.ControlKey entry
                    }

                let _, tree = frame 40 12 ignore (ClientTransition.commitTerminal focused state)
                Expect.isGreaterThan (find entry tree).Clip.Height 0 "focused text editor is visible"

                Expect.isGreaterThan
                    (find (PanelKeys.button PanelKind.SettingsDetail "detail:save") tree).Clip.Height
                    0
                    "save remains visible"

            testCase "MCP actions stay visible above the keybar at 40x12"
            <| fun () ->
                let state = config () |> detail (SettingsDetail.Mount None)
                let screen, tree = frame 40 12 ignore state
                let keybar = find (state.panel.Value.ControlKey "keybar") tree

                for button, label in [ "detail:save", "[Save]"; "detail:cancel", "[Cancel]" ] do
                    let node = find (PanelKeys.button PanelKind.SettingsDetail button) tree
                    Expect.isGreaterThan node.Clip.Height 0 "action has visible rows"
                    Expect.isLessThan node.Bounds.Y keybar.Bounds.Y "action is strictly above keybar"
                    Expect.stringContains screen label "action is drawn"

                let _, normal = frame 84 24 ignore (config () |> detail SettingsDetail.Instructions)

                match
                    (find (PanelKeys.entry PanelKind.SettingsDetail (field ConfigFieldId.Instructions)) normal)
                        .Element.Node
                with
                | Edit(spec, _) -> Expect.equal spec.MinimumRows 5 "normal viewport retains five-row well"
                | _ -> failtest "expected instructions editor"
            testCase "short terminal clamps wells and keeps actions and keybar visible"
            <| fun () ->
                for width, height in [ 80, 24; 40, 12 ] do
                    let state = config () |> detail SettingsDetail.Instructions
                    let screen, tree = frame width height ignore state

                    let save = find (PanelKeys.button PanelKind.SettingsDetail "detail:save") tree

                    let keybar = find (state.panel.Value.ControlKey "keybar") tree
                    Expect.isLessThan save.Bounds.Y keybar.Bounds.Y "Save remains above keybar"
                    Expect.stringContains screen "[Save]" "save visible"
                    Expect.stringContains screen "[Cancel]" "cancel visible"
        ]

let private externalTests =
    testList
        "external editor"
        [
            testCase "pending form save refuses opening EDITOR without losing text"
            <| fun () ->
                let key = field (ConfigFieldId.Rules RuleGroup.Allow)

                let state = config () |> detail SettingsDetail.Rules |> setField key "read(src/**)"

                let pending, effects = act (ClientAction.Detail DetailAction.Save) state
                let id, _, _ = defaultSave effects
                Expect.equal (PanelRouter.activeRequest pending pending.panel.Value) (Some id) "form save is pending"
                let refused, effects = act (ClientAction.OpenPanelExternalEditor key) pending
                Expect.isEmpty effects "editor is not launched"

                Expect.equal
                    refused.panel.Value.editors
                    pending.panel.Value.editors
                    "form text and revisions stay intact"

                Expect.equal
                    (PanelRouter.activeRequest refused refused.panel.Value)
                    (Some id)
                    "pending save stays owned"

                Expect.equal
                    refused.notice
                    (Some "Wait for the current request to finish before opening $EDITOR.")
                    "clear refusal"
            testCase "EDITOR return during a pending save survives the ACK closing the form"
            <| fun () ->
                let key = field (ConfigFieldId.Rules RuleGroup.Allow)

                let state = config () |> detail SettingsDetail.Rules |> setField key "read(src/**)"

                let editing, effects = act (ClientAction.OpenPanelExternalEditor key) state

                let target, version =
                    match effects with
                    | [ ClientEffect.OpenExternalEditor(target, version, _, _) ] -> target, version
                    | _ -> failtest "expected editor launch"

                let saving, effects = act (ClientAction.Detail DetailAction.Save) editing
                let saveId, _, _ = defaultSave effects

                Expect.equal
                    (PanelRouter.activeRequest saving saving.panel.Value)
                    (Some saveId)
                    "save started while editor owns terminal"

                let recovered, effects =
                    update (ClientEvent.ExternalEditFinished(target, version, Ok "edited rules")) saving

                Expect.isEmpty effects "return never writes pending form"
                Expect.equal recovered.panel.Value.editors[key].Text "read(src/**)" "pending payload stays intact"

                Expect.equal
                    recovered.notice
                    (Some "Panel changed while editing; edited text saved to Alerts")
                    "recovery notice"

                let draftId, draft = recovered.recoveredDrafts |> List.exactlyOne
                Expect.equal draft.editor.Text "edited rules" "returned text is retained"

                let saved, _ =
                    receive
                        (ServerFrame.Reply(saveId, HostReply.Settings({ settings with version = "saved" })))
                        recovered

                Expect.equal saved.panel.Value.name PanelKind.Settings "save ACK closes form"

                Expect.equal
                    (saved.recoveredDrafts |> List.exactlyOne |> snd).editor.Text
                    "edited rules"
                    "ACK cannot discard recovery"

                let alerts = apply (ClientAction.OpenPanel PanelKind.Notice) saved
                let actions = ResizeArray<ClientAction>()
                let _, tree = frame 110 40 actions.Add alerts
                press "Enter" (find (alerts.panel.Value.ControlKey("copy-recovered:" + draftId)) tree)

                let _, effects =
                    actions
                    |> Seq.fold
                        (fun (state, effects) action -> let next, emitted = act action state in next, effects @ emitted)
                        (alerts, [])

                Expect.equal
                    effects
                    [ ClientEffect.Copy(saved.active.target, "edited rules") ]
                    "Alerts still copy exact returned text"
            for targetField, tabCount, expectedText in
                [
                    MountField.Arguments, 2, "--expected-argument"
                    MountField.Environment, 3, "EXPECTED_ENV"
                ] do
                testCase (sprintf "tabbing from MCP env to %O EDITOR button keeps its explicit target" targetField)
                <| fun () ->
                    let args = field (ConfigFieldId.Mount MountField.Arguments)
                    let env = field (ConfigFieldId.Mount MountField.Environment)

                    let state =
                        config ()
                        |> detail (SettingsDetail.Mount None)
                        |> setField args "--expected-argument"
                        |> setField env "EXPECTED_ENV"

                    let actions = ResizeArray<ClientAction>()
                    let _, tree = frame 84 24 actions.Add state
                    let targets = UiLayout.focusables (UiFocus.scopeOf tree) ""

                    let start =
                        { state.interaction.terminal with
                            FocusedKey = state.panel.Value.ControlKey(PanelKeys.entry PanelKind.SettingsDetail env)
                        }

                    let focused =
                        [ 1..tabCount ]
                        |> List.fold (fun focused _ -> UiFocus.move 1 targets focused) start

                    let expected = ConfigFieldId.Mount targetField

                    Expect.equal
                        focused.FocusedKey
                        (state.panel.Value.ControlKey(
                            PanelKeys.button PanelKind.SettingsDetail ("detail:external-editor:" + expected.key)
                        ))
                        "keyboard reaches explicit button"

                    press "Enter" (find focused.FocusedKey tree)

                    let _, effects =
                        actions
                        |> Seq.fold
                            (fun (state, effects) action ->
                                let next, emitted = act action state in next, effects @ emitted)
                            (state, [])

                    Expect.equal
                        effects
                        [
                            ClientEffect.OpenExternalEditor(
                                ExternalEditTarget.Panel(state.panel.Value.scope, field expected, state.active),
                                state.panel.Value.editors[field expected].Version,
                                expectedText,
                                ".txt"
                            )
                        ]
                        "button launches the selected field as plain text"
            for target, id, extension in multilineTargets do
                testCase (sprintf "Ctrl+G opens %O / %O with %s" target id extension)
                <| fun () ->
                    let state = config () |> detail target |> setField (field id) "original"
                    let actions = ResizeArray<ClientAction>()
                    let _, tree = frame 110 40 actions.Add state
                    press "Ctrl+G" (find (PanelKeys.entry PanelKind.SettingsDetail (field id)) tree)

                    let pending, effects =
                        actions
                        |> Seq.fold
                            (fun (state, effects) action ->
                                let next, emitted = act action state in next, effects @ emitted)
                            (state, [])

                    let editor = state.panel.Value.editors[field id]

                    Expect.equal
                        effects
                        [
                            ClientEffect.OpenExternalEditor(
                                ExternalEditTarget.Panel(state.panel.Value.scope, field id, state.active),
                                editor.Version,
                                "original",
                                extension
                            )
                        ]
                        "scoped effect"

                    let updated, _ =
                        update
                            (ClientEvent.ExternalEditFinished(
                                ExternalEditTarget.Panel(state.panel.Value.scope, field id, state.active),
                                editor.Version,
                                Ok "edited\ntext"
                            ))
                            pending

                    Expect.equal updated.panel.Value.editors[field id].Text "edited\ntext" "matching revision applies"

                    Expect.equal
                        updated.focusOrigin.key
                        (Some(updated.panel.Value.ControlKey(PanelKeys.entry PanelKind.SettingsDetail (field id))))
                        "focus returns to field"
            testCase "Edit in EDITOR button targets the primary multiline field"
            <| fun () ->
                let state =
                    config ()
                    |> detail SettingsDetail.Instructions
                    |> setField (field ConfigFieldId.Instructions) "original"

                let actions = ResizeArray<ClientAction>()
                let _, tree = frame 110 40 actions.Add state
                press "Enter" (find (PanelKeys.button PanelKind.SettingsDetail "detail:external-editor") tree)

                Expect.contains
                    (actions |> Seq.toList |> List.collect actionsOnly)
                    (ClientAction.OpenPanelExternalEditor(field ConfigFieldId.Instructions))
                    "button targets form field"
            for scenario in [ "closed"; "switched"; "changed" ] do
                testCase ("stale return preserves edited text in Alerts when " + scenario)
                <| fun () ->
                    let key = field ConfigFieldId.Instructions

                    let state =
                        config () |> detail SettingsDetail.Instructions |> setField key "original"

                    let pending, effects = act (ClientAction.OpenPanelExternalEditor key) state

                    let target, version =
                        match effects with
                        | [ ClientEffect.OpenExternalEditor(target, version, _, _) ] -> target, version
                        | _ -> failtest "expected edit effect"

                    let changed =
                        match scenario with
                        | "closed" -> apply ClientAction.ClosePanel pending
                        | "switched" -> pending |> apply ClientAction.ClosePanel |> detail SettingsDetail.Instructions
                        | _ -> setField key "newer" pending

                    let recovered, effects =
                        update (ClientEvent.ExternalEditFinished(target, version, Ok "precious edited text")) changed

                    Expect.isEmpty effects "no unsolicited writes"

                    Expect.equal
                        recovered.notice
                        (Some "Panel changed while editing; edited text saved to Alerts")
                        "clear notice"

                    if scenario = "changed" then
                        Expect.equal recovered.panel.Value.editors[key].Text "newer" "newer text retained"

                    let id, draft = recovered.recoveredDrafts |> List.exactlyOne
                    Expect.equal draft.editor.Text "precious edited text" "returned text never discarded"
                    let _, copied = act (ClientAction.CopyRecovered id) recovered

                    Expect.equal
                        copied
                        [ ClientEffect.Copy(recovered.active.target, "precious edited text") ]
                        "copy access"

                    let alerts = apply (ClientAction.OpenPanel PanelKind.Notice) recovered
                    let _, tree = frame 110 40 ignore alerts

                    find (alerts.panel.Value.ControlKey("copy-recovered:" + id)) tree |> ignore
            testCase "editor error keeps current form text"
            <| fun () ->
                let key = field ConfigFieldId.Instructions

                let state =
                    config () |> detail SettingsDetail.Instructions |> setField key "original"

                let editor = state.panel.Value.editors[key]

                let updated, _ =
                    update
                        (ClientEvent.ExternalEditFinished(
                            ExternalEditTarget.Panel(state.panel.Value.scope, key, state.active),
                            editor.Version,
                            Error "editor failed"
                        ))
                        state

                Expect.equal updated.panel.Value.editors[key] editor "error preserves editor including revision"
                Expect.equal updated.notice (Some "editor failed") "error visible"
            testCase "Profile system prompt uses Markdown and five-row well"
            <| fun () ->
                let state =
                    initial ()
                    |> PanelRouter.openPanel (PanelPage.ProfileDetail(ProfileForm.Create ProfileDetail.New))

                let key = field (ConfigFieldId.Profile ProfileField.SystemPrompt)

                let state =
                    PanelRouter.update
                        (DetailForms.seedValues [ ConfigFieldId.Profile ProfileField.SystemPrompt, "prose" ])
                        state

                let _, effects = act (ClientAction.OpenPanelExternalEditor key) state

                match effects with
                | [ ClientEffect.OpenExternalEditor(ExternalEditTarget.Panel(_, actual, _), _, "prose", ".md") ] ->
                    Expect.equal actual key "profile prompt target"
                | _ -> failtestf "Unexpected effect %O" effects

                let screen, tree = frame 110 50 ignore state
                Expect.stringContains screen "[Edit in $EDITOR]" "profile has editor action"

                match (find (PanelKeys.entry PanelKind.ProfileDetail key) tree).Element.Node with
                | Edit(spec, _) -> Expect.equal spec.MinimumRows 5 "profile well minimum"
                | _ -> failtest "expected profile well"
        ]

let private runtimeTest =
    testCaseTask "panel editor suspends the terminal and round-trips through runWithEffects"
    <| fun () ->
        Fixtures.withDirectory "galatea-m3-editor-" (fun root ->
            task {
                use peer = new ClientConnectionFixture()
                use lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 20.)
                let token = lifetime.Token
                let terminal = TerminalTestFixture.TestPresentation(width = 100, height = 36)

                let edits =
                    Channel.CreateUnbounded<(string * string) * TaskCompletionSource<Result<string, string>>>()

                let edit input (cancellation: CancellationToken) =
                    let result =
                        TaskCompletionSource<Result<string, string>>(
                            TaskCreationOptions.RunContinuationsAsynchronously
                        )

                    edits.Writer.TryWrite(input, result) |> ignore
                    result.Task.WaitAsync cancellation

                let running =
                    TestTerminalClient.runWithEffects
                        (Some edit)
                        None
                        terminal.Device
                        terminal.Attachments
                        (fun _ -> Ok())
                        root
                        "draft"
                        peer.Connection
                        token

                do!
                    withAsyncCleanup
                        (fun () ->
                            task {
                                do! terminal.WaitForFocusedRegion("composer", token)
                                terminal.Push "/config\r"
                                do! terminal.WaitFor("◇ Config", token)
                                do! terminal.WaitForFocusedMetric(listKey, token)
                                terminal.Push "/instructions"
                                do! terminal.WaitFor("Instructions", token)
                                terminal.Push "\u001b[B\r"

                                let key =
                                    PanelKeys.entry PanelKind.SettingsDetail (field ConfigFieldId.Instructions)

                                do! terminal.WaitForFocusedMetric(key, token)
                                terminal.Push "panel text\u0007"
                                let! (input, extension), result = edits.Reader.ReadAsync token

                                Expect.equal
                                    (input, extension)
                                    ("panel text", ".md")
                                    "panel draft reaches injected worker"

                                Expect.isFalse terminal.App.Value.Running "terminal suspended before editor starts"
                                result.SetResult(Ok "returned from editor\nsecond line")
                                do! terminal.WaitFor("returned from editor", token)
                                do! terminal.WaitForFocusedMetric(key, token)
                                Expect.isTrue terminal.App.Value.Running "terminal resumed"
                                terminal.Push "\u0013"
                                do! terminal.WaitForFocusedMetric(listKey, token)
                                terminal.Push "\r"
                                do! terminal.WaitFor("returned from editor", token)
                            })
                        (fun () ->
                            task {
                                lifetime.Cancel()
                                do! running.WaitAsync(TimeSpan.FromSeconds 5.)
                            })
            })


let tests =
    testList
        "config editor"
        [
            testList "unit" [ formTests; externalTests ]
            testList "integration" [ runtimeTest ]
        ]
